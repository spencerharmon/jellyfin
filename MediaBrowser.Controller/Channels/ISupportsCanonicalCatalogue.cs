#nullable disable

using System.Threading;
using System.Threading.Tasks;

namespace MediaBrowser.Controller.Channels
{
    /// <summary>
    /// Optional, additive capability for <see cref="IChannel"/> implementations that
    /// separate their <em>canonical catalogue</em> from their user-facing browse view.
    /// <para>
    /// A channel that implements this interface opts in to two semantics:
    /// </para>
    /// <list type="number">
    /// <item><description>
    /// <see cref="GetCanonicalChannelItems"/> returns the authoritative, unfiltered
    /// immediate children of a folder (including dormant / not-yet-playable titles).
    /// It is consumed only by <see cref="IChannelCatalogueSyncManager.SyncCanonicalCatalogueAsync"/>
    /// (and the channel refresh scheduled task) to persist the catalogue, so every title
    /// keeps a stable BaseItem id and hierarchy and is visible to native search. A title
    /// absent from a canonical snapshot of a folder that was synced is a genuine removal
    /// and is deleted from the library.
    /// </description></item>
    /// <item><description>
    /// <see cref="IChannel.GetChannelItems"/> becomes a non-destructive per-user
    /// <em>projection</em>: browse persists/updates the returned members but never deletes
    /// catalogue records it omits, and both cache misses and cache hits return only the
    /// projected members (scoped per user). Hiding or filtering an item in one user's view
    /// therefore never deletes it for anyone else or from search.
    /// </description></item>
    /// </list>
    /// Channels that do not implement this interface keep the existing behaviour, where
    /// each folder response is authoritative and absent members are deleted.
    /// </summary>
    public interface ISupportsCanonicalCatalogue
    {
        /// <summary>
        /// Gets the canonical (unfiltered, user-independent) immediate children of a folder.
        /// </summary>
        /// <param name="query">The query. <see cref="InternalChannelItemQuery.FolderId"/> is <c>null</c> for the channel root;
        /// <see cref="InternalChannelItemQuery.UserId"/> is always empty.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The complete canonical listing of that folder (not a page).</returns>
        Task<ChannelItemResult> GetCanonicalChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken);
    }
}
