#nullable disable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace MediaBrowser.Controller.Channels
{
    /// <summary>
    /// Persists the canonical catalogue of a channel implementing
    /// <see cref="ISupportsCanonicalCatalogue"/>. Implemented by <c>ChannelManager</c> and
    /// registered as a sibling service of <see cref="IChannelManager"/> (a new interface,
    /// so existing <see cref="IChannelManager"/> implementers stay binary compatible).
    /// </summary>
    public interface IChannelCatalogueSyncManager
    {
        /// <summary>
        /// Persists the canonical children of a channel folder (and, optionally, of every
        /// canonical sub-folder) and deliberately removes records that are absent from that
        /// canonical snapshot. Records outside the synced folders are never touched.
        /// </summary>
        /// <param name="channelId">The internal channel BaseItem id.</param>
        /// <param name="externalFolderId">The external folder id, or <c>null</c> for the channel root.
        /// A non-root folder must already be persisted.</param>
        /// <param name="recursive">Whether to also sync every canonical sub-folder.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The sync outcome.</returns>
        Task<ChannelCatalogueSyncResult> SyncCanonicalCatalogueAsync(
            Guid channelId,
            string externalFolderId,
            bool recursive,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The outcome of a canonical catalogue sync.
    /// </summary>
    public sealed class ChannelCatalogueSyncResult
    {
        /// <summary>
        /// Gets or sets the number of folders whose canonical listing was synced.
        /// </summary>
        public int FoldersSynced { get; set; }

        /// <summary>
        /// Gets or sets the number of canonical items persisted or confirmed.
        /// </summary>
        public int ItemsPersisted { get; set; }

        /// <summary>
        /// Gets or sets the number of records removed because a synced canonical snapshot no longer lists them.
        /// </summary>
        public int ItemsRemoved { get; set; }
    }
}
