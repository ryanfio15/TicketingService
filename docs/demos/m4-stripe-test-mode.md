# M4 demo: an end-to-end purchase in Stripe test mode

M4's second exit criterion is "end-to-end purchase in Stripe test mode". **This one has to be run
by the maintainer**, because it needs real Stripe test keys. The automated suite covers the same
pipeline against the in-memory adapter, as CLAUDE.md requires — a suite that depends on a third
party's sandbox fails for reasons that have nothing to do with the code.

Every command here is Windows PowerShell 5.1.

## What is already proven without Stripe

574 automated tests, including `PurchaseFlowTests`, drive cart → hold → checkout → payment →
webhook → confirmed order over HTTP against real SQL Server. What this demo adds is only the
adapter: that `StripePaymentGateway` talks to Stripe correctly, and that Stripe's real webhook
signature verifies. The saga itself is already covered.

## 1. Get test keys

From the Stripe dashboard in **test mode**: the secret key (`sk_test_…`) and, after step 3, the
webhook signing secret (`whsec_…`).

## 2. Store them as user secrets

Never in `appsettings*.json`, which CLAUDE.md forbids and which would commit them.

```powershell
cd src\Ticketing.Api
dotnet user-secrets set "Payments:Provider" "stripe"
dotnet user-secrets set "Payments:Stripe:SecretKey" "sk_test_REPLACE_ME"
cd ..\..
```

## 3. Forward webhooks to the local API

Stripe cannot reach `localhost`, so its CLI tunnels the callbacks.

```powershell
stripe login
stripe listen `
    --events 'payment_intent.succeeded,payment_intent.payment_failed,payment_intent.canceled' `
    --forward-to http://localhost:5070/api/v1/webhooks/payments/stripe
```

**Quote the event list.** In PowerShell a bare `a,b,c` is an *array*, which is passed to a native
executable as three space-separated arguments — so the CLI sees one event named
`"payment_intent.succeeded payment_intent.payment_failed payment_intent.canceled"` and warns that
it "isn't a valid event", then forwards nothing useful. The single quotes keep it one string.

`--events` is required by recent Stripe CLI versions, and naming the three explicitly is better
than `--all-snapshot` here. `PaymentWebhookService` branches on the **intent's status**, not the
event's name, so anything that is not `succeeded` takes the decline path. Forwarding everything
would hand it `payment_intent.created` — whose status is `requires_payment_method` — and if that
event raced ahead of the API saving its `Payment` row it would be a no-op, but if it arrived after,
it would mark a perfectly healthy payment `Failed`. Only forward the events the handler means.

(`--all-thin` is for Stripe's v2 thin events, which this adapter does not consume; the v1 snapshot
payload is what `EventUtility.ConstructEvent` parses.)

That prints a signing secret. Store it, then restart the API so it is picked up:

```powershell
cd src\Ticketing.Api
dotnet user-secrets set "Payments:Stripe:WebhookSecret" "whsec_REPLACE_ME"
cd ..\..
```

## 4. Start the stack

Three processes, each in its own window, all three running for the whole demo: `stripe listen`
from step 3, the API, and **the worker**.

```powershell
docker compose up -d
dotnet run --project src\Ticketing.Api
```

```powershell
dotnet run --project src\Ticketing.Worker
```

**The worker is not optional.** Hold expiry, outbox dispatch and the order reconciler all live
there, so without it: `order.created` sits in `OutboxMessages` forever with `DispatchedAt` null,
lapsed holds are never reclaimed (so `held` keeps counting units nobody is buying), and nothing
recovers an order whose webhook went missing. The API alone can take a payment and confirm an
order, which is what makes the omission easy to miss — everything looks fine until you check the
tables.

A restart of either process is safe at any point: every step is a committed transaction, and the
reconciler finishes whatever was in flight.

## 5. Create something to sell

The seeded organization and a product with a priced ticket type and a slot are needed first. Get a
token from Keycloak, then drive the catalog endpoints.

The client is `ticketing-web` — the only realm client with direct access grants enabled, and the
one whose audience mapper puts `ticketing-api` in the token. `ticketing-api` is confidential with
the password grant off, and `ticketing-partner` is client-credentials only. The users are the two
seeded in `docker/keycloak/ticketing-realm.json`: `admin@ticketing.local` / `admin` (OrgAdmin) and
`gate@ticketing.local` / `gate` (GateStaff).

`kind = 1` is `ProductKind.Event`. Since ADR 0006 the API also accepts `kind = "Event"`, and
*sends* names rather than numbers; the numeric form still works on input, which is why this
command is unchanged.

```powershell
$token = (Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8180/realms/ticketing/protocol/openid-connect/token" `
    -Body @{
        grant_type = "password"
        client_id = "ticketing-web"
        username = "admin@ticketing.local"
        password = "admin"
    }).access_token

$headers = @{ Authorization = "Bearer $token" }

$venue = Invoke-RestMethod -Method Post -Uri "http://localhost:5070/api/v1/venues" `
    -Headers $headers -ContentType "application/json" `
    -Body '{"name":"Demo Theatre","timeZoneId":"America/New_York","maxCapacity":200}'

$product = Invoke-RestMethod -Method Post -Uri "http://localhost:5070/api/v1/products" `
    -Headers $headers -ContentType "application/json" `
    -Body (@{ venueId = $venue.id; name = "Demo Show"; kind = 1; defaultSlotCapacity = 100 } | ConvertTo-Json)

Invoke-RestMethod -Method Post -Headers $headers -ContentType "application/json" `
    -Uri "http://localhost:5070/api/v1/products/$($product.id)/ticket-types" `
    -Body '{"code":"ADULT","name":"Adult","basePrice":{"amount":"25.00","currency":"USD"},"minPerOrder":1,"maxPerOrder":10}'

Invoke-RestMethod -Method Post -Headers $headers -ContentType "application/json" `
    -Uri "http://localhost:5070/api/v1/products/$($product.id)/slots" `
    -Body '{"startDate":"2027-06-01","endDate":"2027-06-01","firstStartTime":"19:30","lastStartTime":"19:30","intervalMinutes":0,"durationMinutes":120,"salesCloseMinutesBeforeStart":0}'

Invoke-RestMethod -Method Post -Headers $headers -ContentType "application/json" `
    -Uri "http://localhost:5070/api/v1/products/$($product.id)/publish"

$slots = Invoke-RestMethod -Headers $headers `
    -Uri "http://localhost:5070/api/v1/products/$($product.id)/slots"
$slotId = $slots.items[0].id
$ticketTypes = Invoke-RestMethod -Headers $headers `
    -Uri "http://localhost:5070/api/v1/products/$($product.id)/ticket-types"
$ticketTypeId = $ticketTypes.items[0].id
```

## 6. Buy something

```powershell
$cart = Invoke-RestMethod -Method Post -Uri "http://localhost:5070/api/v1/carts" `
    -Headers ($headers + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) `
    -ContentType "application/json" -Body '{}'

Invoke-RestMethod -Method Post -Uri "http://localhost:5070/api/v1/carts/$($cart.id)/items" `
    -Headers ($headers + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) `
    -ContentType "application/json" `
    -Body (@{ slotId = $slotId; ticketTypeId = $ticketTypeId; quantity = 2 } | ConvertTo-Json)

$checkout = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:5070/api/v1/carts/$($cart.id)/checkout" `
    -Headers ($headers + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() })

$checkout.order.status        # PendingPayment
$checkout.clientSecret        # pi_..._secret_...
```

Statuses come back as **names** (ADR 0006). `OrderStatus` is one of `PendingPayment`,
`Confirmed`, `PartiallyRefunded`, `Refunded`, `Cancelled`, `Expired`, or `RefundedUnavailable` —
the last meaning the buyer paid but the units had gone, which is the late-payment path.
`PaymentStatus` is `Pending`, `Succeeded`, `Failed`, `Refunded` or `PartiallyRefunded`.

## 7. Pay the intent

The client secret is what a browser would hand to Stripe's Payment Element. For the demo, confirm
it with the CLI instead, using Stripe's test card:

```powershell
$intentId = ($checkout.clientSecret -split "_secret_")[0]
stripe payment_intents confirm $intentId `
    -d "payment_method=pm_card_visa" `
    -d "return_url=https://example.com/return"
```

`return_url` is required even though `pm_card_visa` never redirects. `StripePaymentGateway`
creates the intent with `AutomaticPaymentMethods.Enabled = true` and leaves `AllowRedirects` at
Stripe's default of `always`, so the intent permits methods such as Klarna that send the buyer
off-site. In production the browser's Payment Element supplies the return URL; the CLI has no page
to return to, so Stripe refuses the confirm with `invalid_request_error` until one is given. The
URL is never visited. Do not "fix" this by setting `AllowRedirects = Never` in the adapter — that
would quietly drop every redirect-based payment method from the real checkout to make a demo
command shorter.

`stripe listen` should show `payment_intent.succeeded` being forwarded, and the API should log the
webhook being applied.

**Do this promptly.** Checkout extends the hold to `Hold.CheckoutHoldMinutes` (15 minutes), and
conversion guards on `ExpiresAt > @AsOf` (`InventoryRepository.cs:139`). Confirm after that window
and the payment succeeds at Stripe while the units are gone, which takes the late-payment path:
the order is refunded automatically rather than oversold. Correct behaviour, and worth seeing
once, but it is not the happy path this step is demonstrating. If the hold has lapsed, start a
fresh cart at step 6 — the catalog from step 5 is reusable.

## 8. Check what happened

```powershell
$order = Invoke-RestMethod -Headers $headers `
    -Uri "http://localhost:5070/api/v1/orders/$($checkout.order.id)"

$order.status                 # Confirmed
$order.confirmedAt            # set
$order.payment.status         # Succeeded
$order.lines[0].breakdown     # the frozen breakdown, read back not recomputed

Invoke-RestMethod -Headers $headers `
    -Uri "http://localhost:5070/api/v1/slots/$slotId/availability"
# sold 2, held 0 -- the holds converted
```

## What to look for

- **`status` is `Confirmed`, not `PendingPayment`.** The webhook arrived, verified, and was
  applied.
- **`sold` moved from 0 to 2 and `held` back to 0.** The holds converted rather than being
  released or left behind.
- **Replaying the webhook changes nothing.** `stripe events resend <event_id>` should leave `sold`
  at 2: the inbox deduplicates on Stripe's event id.
- **A forged webhook is refused.** Posting a body with a wrong `Stripe-Signature` returns 400 and
  confirms nothing.

## Clearing up

```powershell
cd src\Ticketing.Api
dotnet user-secrets remove "Payments:Provider"
dotnet user-secrets remove "Payments:Stripe:SecretKey"
dotnet user-secrets remove "Payments:Stripe:WebhookSecret"
cd ..\..
```

Removing `Payments:Provider` returns the API to the in-memory adapter, which is what the tests and
local development use.
