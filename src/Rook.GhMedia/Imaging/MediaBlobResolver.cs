using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Imaging
{
    public sealed record ResolvedMediaInput(
        Guid? ArtifactId,
        string BlobPath,
        string Role);

    /// <summary>
    /// Resolves full-resolution media inputs at execution/preview time into both
    /// their materialized <see cref="ArtifactId"/> (picking up newly completed upstream
    /// cascade entries from <see cref="RecipeCacheStore"/>) and requested <c>Role</c>
    /// blob path (never silently substituting a video container or wrong role).
    /// </summary>
    public static class MediaBlobResolver
    {
        public static async Task<ResolvedMediaInput> ResolveMediaInputAsync(
            MediaToken token,
            IRookMediaClient client,
            RecipeCacheStore cacheStore,
            CancellationToken ct)
        {
            if (token == null)
                throw new ArgumentNullException(nameof(token));

            string requestedRole = string.IsNullOrWhiteSpace(token.Role) ? "image" : token.Role;

            // 1) An explicit materialized ArtifactId (e.g. from a Frozen or saved token) always takes precedence
            //    so RecipeCacheStore entries for a different artifact sharing the same recipe never substitute IDs/pixels.
            if (token.ArtifactId is { } explicitId && explicitId != Guid.Empty)
            {
                string? directPath = TryGetExistingPath(token, requestedRole);
                if (directPath != null)
                    return new ResolvedMediaInput(explicitId, directPath, requestedRole);

                if (cacheStore.TryGet(token.RecipeHash, out var matchingCache)
                    && matchingCache != null
                    && matchingCache.Token.ArtifactId == explicitId)
                {
                    string? cachedPath = TryGetExistingPath(matchingCache.Token, requestedRole);
                    if (cachedPath != null)
                        return new ResolvedMediaInput(explicitId, cachedPath, requestedRole);
                }

                return await ResolveFromArtifactEndpointAsync(explicitId, requestedRole, client, ct).ConfigureAwait(false);
            }

            // 2) Planned/unmaterialized token: resolve newly materialized cascade output from RecipeCacheStore.
            //    When a planned composite/sheet token carries ExpectedCacheKey, require that parent-qualified entry
            //    instead of falling back to an unqualified RecipeHash that may belong to another upstream artifact.
            string plannedLookupKey = token.GetPlannedCacheLookupKey();
            if (cacheStore.TryGet(plannedLookupKey, out var cached) && cached != null)
            {
                var mat = cached.Token;
                Guid? matId = mat.ArtifactId is { } mid && mid != Guid.Empty ? mid : null;
                string? matPath = TryGetExistingPath(mat, requestedRole);
                if (matPath != null)
                    return new ResolvedMediaInput(matId, matPath, requestedRole);

                if (matId is { } fetchId && fetchId != Guid.Empty)
                    return await ResolveFromArtifactEndpointAsync(fetchId, requestedRole, client, ct).ConfigureAwait(false);
            }

            // 3) Direct un-materialized preview/file path on planned token itself.
            string? unmaterializedPath = TryGetExistingPath(token, requestedRole);
            if (unmaterializedPath != null)
                return new ResolvedMediaInput(null, unmaterializedPath, requestedRole);

            throw new InvalidOperationException(
                $"Full-resolution '{requestedRole}' blob for recipe [{token.RecipeHash[..Math.Min(8, token.RecipeHash.Length)]}] is unavailable on disk. Re-run upstream nodes first.");
        }

        private static string? TryGetExistingPath(MediaToken token, string requestedRole)
        {
            string? candidate = token.GetPathForRole(requestedRole);
            if (string.IsNullOrWhiteSpace(candidate)
                && string.Equals(token.Role, requestedRole, StringComparison.Ordinal))
            {
                candidate = token.FilePath;
            }

            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate) && new FileInfo(candidate).Length > 0)
                return candidate;

            return null;
        }

        private static async Task<ResolvedMediaInput> ResolveFromArtifactEndpointAsync(
            Guid artifactId,
            string requestedRole,
            IRookMediaClient client,
            CancellationToken ct)
        {
            var env = await client.GetArtifactAsync(artifactId, ct).ConfigureAwait(false);
            if (env.RolePaths.TryGetValue(requestedRole, out var rolePath)
                && !string.IsNullOrWhiteSpace(rolePath)
                && File.Exists(rolePath)
                && new FileInfo(rolePath).Length > 0)
            {
                return new ResolvedMediaInput(artifactId, rolePath, requestedRole);
            }

            // Only fall back to top-level FilePath when artifact itself is an image (never a video MP4!).
            if (string.Equals(requestedRole, "image", StringComparison.Ordinal)
                && !string.Equals(env.Kind, "generated_video", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(env.FilePath)
                && File.Exists(env.FilePath)
                && new FileInfo(env.FilePath).Length > 0)
            {
                return new ResolvedMediaInput(artifactId, env.FilePath!, requestedRole);
            }

            throw new InvalidOperationException(
                $"Artifact {artifactId:D} does not have a readable '{requestedRole}' image blob on disk.");
        }
    }
}
