#pragma warning disable CS1591

using System;
using System.Threading;
using System.Threading.Tasks;

namespace MediaBrowser.Controller.Channels
{
    /// <summary>
    /// Persists the canonical catalogue of an <see cref="IChannelCatalogue"/> channel.
    /// Implemented by <c>ChannelManager</c> and registered as a sibling service of
    /// <see cref="IChannelManager"/> (a new interface rather than an
    /// <see cref="IChannelManager"/> member, preserving binary compatibility for plugins).
    /// </summary>
    public interface IChannelCatalogueSyncManager
    {
        /// <summary>
        /// Synchronises the canonical children of one channel folder into the library.
        /// Children are created/updated with stable ids under the folder; persisted children
        /// of that folder absent from the canonical snapshot are deleted (a genuine removal).
        /// Browse caches and user-filtered projections are neither read nor written.
        /// </summary>
        /// <param name="channelId">The internal channel BaseItem id.</param>
        /// <param name="folderId">The internal BaseItem id of the folder to sync, or
        /// <see cref="Guid.Empty"/> for the channel root.</param>
        /// <param name="recursive">Whether to also sync every canonical sub-folder.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The sync statistics.</returns>
        /// <exception cref="InvalidOperationException">The channel does not implement <see cref="IChannelCatalogue"/>.</exception>
        Task<ChannelCatalogueSyncResult> SyncChannelCatalogueAsync(
            Guid channelId,
            Guid folderId,
            bool recursive,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// The result of <see cref="IChannelCatalogueSyncManager.SyncChannelCatalogueAsync"/>.
    /// </summary>
    public sealed class ChannelCatalogueSyncResult
    {
        /// <summary>Gets or sets the number of folders whose canonical snapshot was applied.</summary>
        public int Folders { get; set; }

        /// <summary>Gets or sets the number of canonical items persisted (created or confirmed).</summary>
        public int Items { get; set; }

        /// <summary>Gets or sets the number of persisted items removed because the canonical snapshot no longer lists them.</summary>
        public int Removed { get; set; }
    }
}
