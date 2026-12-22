namespace Ticketing.Domain.Channels;

/// <summary>
/// One product a channel is permitted to sell, under
/// <see cref="ChannelCatalogMode.ListedOnly"/> (spec section 8).
/// </summary>
/// <remarks>
/// A record class rather than a record struct: EF Core requires an owned collection's element to
/// be a reference type, for the reason already recorded for <c>AppUserRole</c>. Equality stays
/// structural, which the set replacement in <see cref="Channel.SetCatalog"/> relies on.
///
/// It carries only the product. The owning channel is a shadow foreign key, exactly as
/// <c>AppUserRole</c>'s owner is: declaring the owner's id as a real property here made EF treat
/// the entry as already keyed and skip the insert entirely, so a catalogue could be set, read
/// back from the aggregate in memory, and still be empty in the database.
///
/// The grant is per product rather than per ticket type. Spec section 8 names both, but a ticket
/// type belongs to exactly one product, so listing types would let a channel be granted a type
/// whose product it may not sell -- a contradiction the model should not be able to express.
/// Per-type restriction is a narrowing of this and can be added without moving what is here.
/// </remarks>
/// <param name="ProductId">The product the channel may sell.</param>
public sealed record ChannelCatalogEntry(Guid ProductId);
