#pragma warning disable CS1591

using System.Threading;
using System.Threading.Tasks;

namespace MediaBrowser.Controller.Channels
{
    /// <summary>
    /// Optional, additive capability for an <see cref="IChannel"/> that separates its
    /// <em>canonical catalogue</em> from its user-facing <em>browse projection</em>.
    /// <para>
    /// A channel that does not implement this interface keeps the historical contract:
    /// <see cref="IChannel.GetChannelItems"/> is an authoritative folder snapshot and the
    /// channel manager deletes every persisted child absent from it.
    /// </para>
    /// <para>
    /// A channel that implements it opts in to:
    /// <list type="bullet">
    /// <item><see cref="GetCatalogueItems"/> — the full, user-independent, authoritative
    /// children of one folder (including titles that are not currently playable). It is
    /// only consumed by <see cref="IChannelCatalogueSyncManager.SyncChannelCatalogueAsync"/>,
    /// which persists those children as BaseItems (stable ids, real hierarchy, globally
    /// searchable) and removes persisted children genuinely absent from the snapshot.</item>
    /// <item><see cref="IChannel.GetChannelItems"/> — a non-authoritative, possibly
    /// user-filtered projection used for REST browse. Its items are upserted, the browse
    /// result is restricted to exactly the projected items on both a cache miss and a
    /// cache hit, and omission from a projection never deletes anything.</item>
    /// </list>
    /// </para>
    /// </summary>
    public interface IChannelCatalogue
    {
        /// <summary>
        /// Gets the canonical, user-independent children of a folder.
        /// </summary>
        /// <param name="query">The query. <see cref="InternalChannelItemQuery.FolderId"/> is the
        /// external folder id (<c>null</c>/empty for the channel root);
        /// <see cref="InternalChannelItemQuery.UserId"/> is always empty.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The complete children of the folder. Paging is not applied by the manager.</returns>
        Task<ChannelItemResult> GetCatalogueItems(InternalChannelItemQuery query, CancellationToken cancellationToken);
    }
}
