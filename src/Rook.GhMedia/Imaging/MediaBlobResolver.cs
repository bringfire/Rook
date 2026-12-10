using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Imaging
{
    /// <summary>
    /// Resolves full-resolution image blobs from <see cref="RecipeCacheStore"/> or
    /// <see cref="IRookMediaClient.GetArtifactAsync"/> (never from UI thumbnails)
    /// so reopened .gh files with stripped paths and upstream nodes replay reliably.
    /// </summary>
    internal static class MediaBlobResolver
    {
        public static async Task<string> ResolveImageBlobPathAsync(
            MediaToken token,
            IRookMediaClient client,
            RecipeCacheStore cacheStore,
            CancellationToken ct)
        {
            if (token == null)
                throw new ArgumentNullException(nameof(token));

            string? direct = token.GetPathForRole(string.IsNullOrWhiteSpace(token.Role) ? "image" : token.Role)
                ?? token.GetPathForRole("image")
                ?? token.FilePath;
            if (!string.IsNullOrWhiteSpace(direct) && File.Exists(direct) && new FileInfo(direct).Length > 0)
                return direct!;

            if (cacheStore.TryGet(token.RecipeHash, out var cached) && cached != null)
            {
                string? cachedPath = cached.Token.GetPathForRole("image") ?? cached.Token.FilePath;
                if (!string.IsNullOrWhiteSpace(cachedPath) && File.Exists(cachedPath) && new FileInfo(cachedPath).Length > 0)
                    return cachedPath!;
            }

            var artifactId = token.ArtifactId;
            if (artifactId is { } id && id != Guid.Empty)
            {
                var env = await client.GetArtifactAsync(id, ct).ConfigureAwait(false);
                if (env.RolePaths.TryGetValue("image", out var rolePath)
                    && !string.IsNullOrWhiteSpace(rolePath)
                    && File.Exists(rolePath)
                    && new FileInfo(rolePath).Length > 0)
                {
                    return rolePath;
                }
            }

            throw new InvalidOperationException(
                $"Full-resolution 'image' blob for recipe [{token.RecipeHash[..Math.Min(8, token.RecipeHash.Length)]}] is unavailable on disk. Re-run upstream nodes first.");
        }
    }
}
