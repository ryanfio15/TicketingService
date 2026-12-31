# 0032. The storefront collects money on the provider's own page

- Status: accepted
- Date: 2026-12-31
- Deciders: maintainer
- Builds on: [ADR 0029](0029-the-interfaces-are-blazor-clients-of-the-api.md) (the storefront is a
  confidential client of the API); spec sections 6 and 9

## Context

[ADR 0029](0029-the-interfaces-are-blazor-clients-of-the-api.md) built a storefront that lists what
is on sale and what it costs, and deliberately stopped before the basket. The reason it stopped was
recorded at the time: a public page that collects card details is a compliance question before it is
a user-interface one, because invariant 6 says **no card data is ever received, logged or stored**
by this system.

Everything behind the API already exists and is tested: carts place holds, checkout freezes prices
and starts a payment, the webhook confirms the order and issues the tickets, and the reconciler and
the expiry sweep finish whatever the buyer abandons. What was missing is the shopper-facing surface
on top of them, and the decision about where a card number is typed.

Two facts constrained the answer, and both were checked rather than assumed:

- **The API was built for the other surface.** `IPaymentGateway.CreateIntentAsync` returns a
  `ClientSecret`, documented as "the token the client app gives the provider's hosted fields", and
  `CheckoutResponse` carries it. That is Stripe.js collecting the card in an iframe on *our* page.
  Nothing consumes it today: no interface has ever taken money.
- **The storefront is static server-rendered.** `Program.cs` calls `AddRazorComponents()` with no
  interactive render mode, and its own comment says interactivity would be added "when the basket
  arrives, and only to the components that need it".

## Decision

### 1. The card is typed on the provider's page, not ours

The shopper is redirected to a Stripe-hosted Checkout page and returns to the storefront afterwards.
No card field exists on any origin of ours, in any form, at any point.

This is the strongest available reading of invariant 6 rather than merely a compliant one. An
embedded Payment Element keeps card data out of our servers too — the fields are in Stripe's iframe
— and would also be SAQ A. The difference is what has to stay true for that to hold: a page of ours
loads a script of theirs and must keep loading the right one, with a content-security policy that
keeps anything else out. With a redirect there is no such page, so there is no such invariant to
maintain.

It also costs nothing in the technology already chosen. A redirect needs no JavaScript, so the
storefront stays static server-rendered with plain form posts and `UseAntiforgery`, and no component
needs a circuit or a WebAssembly download. Embedded fields would have forced interactivity and
Stripe.js into a storefront that currently ships neither.

### 2. The session is additive to the payment port, and the payment reference stays the intent

`IPaymentGateway` gains `CreateCheckoutSessionAsync`, beside `CreateIntentAsync` rather than
replacing it. The client-secret flow stays for any client that wants to embed fields, which is a
real case for a partner's own app, and removing it would be a breaking change for a shape nothing
has outgrown.

**The `Payment` row keeps storing the payment intent's reference, not the session's.** This is the
decision that makes the rest of the system not care which surface was used: `payment_intent.succeeded`
still confirms the order, `GetStatusAsync` still answers the reconciler, `CancelIntentAsync` still
withdraws an unpaid payment, refunds still find the money, and the daily settlement comparison still
matches. A session reference stored instead would have meant a second code path through every one of
those, for no gain to anybody.

The order and organization ids therefore go into the **payment intent's** metadata through
`PaymentIntentData`, not only the session's, because the webhook reads them from the intent.

### 3. One line item, for the order total

Stripe is told the amount as a single line item describing the order, not one line per order line.

The itemised basket is shown by the storefront before the shopper leaves it, so nothing is hidden;
what is avoided is a second place where money is calculated. Order lines carry a frozen breakdown
(invariant 4), and re-deriving a display breakdown for Stripe — unit prices, quantities, fees, tax,
discounts, each rounded to minor units — is a way for the figure on Stripe's page to disagree with
the figure in this database by a penny. The frozen total is the number the buyer owes, and it is the
only number sent.

### 4. The return URLs come from the request, and are refused unless configured

The storefront sends its own success and cancel URLs, and the API refuses any whose origin is not in
a configured allowlist, validated at startup exactly as the CORS policy already is.

An unchecked return URL is an open redirect on a payment flow: whoever holds channel credentials
could point a Stripe return at a page they control, which is a phishing surface rather than an
inconvenience. The alternative — the API building the URLs itself from a storefront address held
against each channel — has no such surface at all, and was rejected only because it needs a column
on `Channel` and a migration outside this milestone. It remains the better end state, and the
allowlist is what makes the request shape safe until then.

### 5. A hosted session outlives its hold, and that is accepted

Spec section 6 extends a hold to **15 minutes** when checkout starts. A Stripe Checkout Session
cannot be set to expire in less than **30**. The two cannot be made to agree, so they are not made
to agree: the session is created at Stripe's minimum and spec section 6 is left alone.

The consequence is real and is accepted rather than hidden. A shopper who pays at minute 20 has
already lost their units, and the existing late-payment path refunds them automatically — the path
spec section 9 defines, which exists because invariant 1 forbids overselling to keep a payment. So
hosted checkout can take money and give it straight back, which an embedded surface driven by our
own clock would not do.

It was accepted because the alternative is worse where it matters most. Holding scarce inventory for
30 minutes instead of 15 doubles the time a popular on-sale is unavailable to everybody else, which
is exactly what the 15 minutes was protecting; and a paid-then-refunded order is a rare, visible,
already-tested outcome rather than a silent one.

## Consequences

- **A second gateway method has to be implemented twice**, in the Stripe adapter and in
  `FakePaymentGateway`. The fake returns a URL at a reserved name that resolves nowhere, carrying
  the payment reference and echoing both return URLs, so a test can read which payment to confirm
  and prove the URLs it sent were passed on. What the suite cannot do is *follow* it: there is no
  page at the other end, and the shopper's part — typing a card — is the one step that by design
  happens somewhere this system cannot see.
- **The Stripe half still has no automated test**, exactly as `CreateIntentAsync` has none, and for
  the reason that adapter's own remarks already give. It is covered by a manual test-mode run.
- **The buying contracts had to move to `Ticketing.Contracts`.** `CreateCartRequest`,
  `CartResponse`, `OrderResponse`, `CheckoutResponse` and `PriceComponentResponse` were in
  `Ticketing.Application`, which ADR 0029 forbids the storefront to reference, so the storefront
  could not have typed a single buying call. No wire format changed.
- **The confirmation page cannot promise tickets.** Issuance happens on the webhook, inside the
  confirming transaction, so a shopper returning from Stripe may arrive before the webhook does. The
  page says the payment went through and that the tickets are being issued, and refreshes — rather
  than showing a ticket list that is empty for reasons the shopper cannot be told.
- **The storefront now holds a cart id per browser**, in a cookie, which is the first state it has
  ever kept about a visitor. It is an opaque identifier and nothing else; the cart itself lives in
  the API, scoped to the channel the storefront sells as.
- **`ChannelPaymentMode` is untouched.** It says *who collects* — our gateway or the partner
  on account — and is not about which surface collects it. Overloading it would have given an
  operator one setting meaning two things.

## Alternatives considered

- **Stripe Payment Element, embedded in our page.** Better flow, no redirect, and the hold clock
  could be shown ticking. Rejected under decision 1: it needs Stripe.js, interactivity and a
  content-security policy on a public page, and it is our page that must keep being right.
- **Keep the client secret and build nothing else.** It is what the API already returns, so the
  storefront could have used it with Stripe.js today. That is the same alternative as above with
  less work, and the same objection.
- **Stripe Payment Links.** No checkout call at all, and no way to hold inventory for the buyer,
  which makes everything in spec section 6 pointless. Right for a venue selling merchandise, wrong
  for anything with capacity.
- **Build the basket, stop before payment.** Honest, and it is what happens if nothing is decided.
  Rejected because a basket that cannot be paid for is not worth a shopper's time, and the
  compliance question would still be sitting there.
