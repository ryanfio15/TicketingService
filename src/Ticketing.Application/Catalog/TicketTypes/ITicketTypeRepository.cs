using Ticketing.Domain.Catalog;

namespace Ticketing.Application.Catalog.TicketTypes;

/// <summary>Persistence for the <see cref="TicketType"/> aggregate.</summary>
public interface ITicketTypeRepository
{
    /// <summary>Stages a new ticket type for insert.</summary>
    /// <param name="ticketType">The ticket type to add.</param>
    void Add(TicketType ticketType);

    /// <summary>Loads a ticket type belonging to a product, for modification.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The tracked ticket type, or null when it does not exist, belongs to another product, or
    /// belongs to another organization.
    /// </returns>
    Task<TicketType?> GetAsync(Guid productId, Guid id, CancellationToken cancellationToken);

    /// <summary>Reads one page of a product's ticket types, ordered by id.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="afterId">Exclusive lower bound from the cursor, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> ticket types.</returns>
    Task<IReadOnlyList<TicketType>> ListAsync(
        Guid productId,
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Whether a product already has a ticket type with the given code.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="code">The normalised (uppercase) code to check.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the code is already in use on that product.</returns>
    Task<bool> CodeExistsAsync(Guid productId, string code, CancellationToken cancellationToken);
}
