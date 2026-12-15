using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.Video;

namespace Rook.GhMedia.Imaging
{
    public sealed record ResolvedMediaInput(
        Guid? ArtifactId,
        string BlobPath,
        string Role,
        string? ContentSha256 = null);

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

            bool isVideoRole = token.Kind == MediaKind.Video
                && string.Equals(requestedRole, "video", StringComparison.OrdinalIgnoreCase);

            // 1) An explicit materialized ArtifactId (e.g. from a Frozen or saved token) always takes precedence
            //    so RecipeCacheStore entries for a different artifact sharing the same recipe never substitute IDs/pixels.
            if (token.ArtifactId is { } explicitId && explicitId != Guid.Empty)
            {
                // For video roles, never trust an unverified token-supplied FilePath directly before consulting cache/endpoint.
                if (!isVideoRole)
                {
                    string? directPath = TryGetExistingPath(token, requestedRole);
                    if (directPath != null)
                        return new ResolvedMediaInput(explicitId, directPath, requestedRole, token.ContentSha256);
                }

                if (cacheStore.TryGet(token.RecipeHash, out var matchingCache)
                    && matchingCache != null
                    && matchingCache.Token.ArtifactId == explicitId)
                {
                    string? cachedPath = TryGetExistingPath(matchingCache.Token, requestedRole);
                    if (cachedPath != null)
                        return new ResolvedMediaInput(explicitId, cachedPath, requestedRole, matchingCache.Token.ContentSha256 ?? token.ContentSha256);
                }

                return await ResolveFromArtifactEndpointAsync(explicitId, requestedRole, client, ct).ConfigureAwait(false);
            }

            // 1.5) Verified or frozen local video token carrying ContentSha256:
            //      prefer direct validated FilePath or verified freeze-store copy BEFORE ExpectedCacheKey so
            //      edits to the original clip or path-stripping on reload never break intact frozen replay.
            if (isVideoRole && !string.IsNullOrWhiteSpace(token.ContentSha256))
            {
                string? directVerifiedLocalPath = TryGetExistingPath(token, requestedRole);
                if (directVerifiedLocalPath != null)
                    return new ResolvedMediaInput(null, directVerifiedLocalPath, requestedRole, token.ContentSha256);

                var (hasFrozen, frozenPath) = await VideoFreezeStore.TryResolveFrozenPathByShaAsync(token.ContentSha256, ct)
                    .ConfigureAwait(false);
                if (hasFrozen)
                    return new ResolvedMediaInput(null, frozenPath, requestedRole, token.ContentSha256);
            }

            // 2) Planned/unmaterialized token: resolve newly materialized cascade output (or transient in-cascade alias).
            string plannedLookupKey = token.GetPlannedCacheLookupKey();
            if (cacheStore.TryGetForExecution(plannedLookupKey, out var cached) && cached != null)
            {
                var mat = cached.Token;
                Guid? matId = mat.ArtifactId is { } mid && mid != Guid.Empty ? mid : null;
                string? resolvedSha = mat.ContentSha256 ?? token.ContentSha256;
                string? matPath = TryGetExistingPath(mat, requestedRole);
                if (matPath != null)
                {
                    if (isVideoRole && matId == null)
                        matPath = LocalVideoPathValidator.ValidateLocalVideoPath(matPath);
                    return new ResolvedMediaInput(matId, matPath, requestedRole, resolvedSha);
                }

                if (matId is { } fetchId && fetchId != Guid.Empty)
                    return await ResolveFromArtifactEndpointAsync(fetchId, requestedRole, client, ct).ConfigureAwait(false);
            }

            // 3) Direct un-materialized preview/file path on planned token itself.
            string? unmaterializedPath = TryGetExistingPath(token, requestedRole);
            if (unmaterializedPath != null)
            {
                if (isVideoRole)
                    unmaterializedPath = LocalVideoPathValidator.ValidateLocalVideoPath(unmaterializedPath);
                return new ResolvedMediaInput(null, unmaterializedPath, requestedRole, token.ContentSha256);
            }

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

            if (string.IsNullOrWhiteSpace(candidate))
                return null;

            if (token.Kind == MediaKind.Video
                && string.Equals(requestedRole, "video", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    candidate = LocalVideoPathValidator.ValidateLocalVideoPath(candidate);
                    return candidate;
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
            }

            if (File.Exists(candidate) && new FileInfo(candidate).Length > 0)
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
                var validatedRolePath = string.Equals(requestedRole, "video", StringComparison.OrdinalIgnoreCase)
                    ? LocalVideoPathValidator.ValidateLocalVideoPath(rolePath)
                    : rolePath;
                return new ResolvedMediaInput(artifactId, validatedRolePath, requestedRole);
            }

            // Only fall back to top-level FilePath when artifact itself is an image (never a video MP4/MOV/WEBM!).
            if (string.Equals(requestedRole, "image", StringComparison.Ordinal)
                && !RookMediaHttpClient.IsVideoArtifactKind(env.Kind)
                && !string.IsNullOrWhiteSpace(env.FilePath)
                && File.Exists(env.FilePath)
                && new FileInfo(env.FilePath).Length > 0)
            {
                return new ResolvedMediaInput(artifactId, env.FilePath!, requestedRole);
            }

            // Or for video role-less envelopes (generated_video / imported_video).
            if (string.Equals(requestedRole, "video", StringComparison.Ordinal)
                && RookMediaHttpClient.IsVideoArtifactKind(env.Kind)
                && !string.IsNullOrWhiteSpace(env.FilePath)
                && File.Exists(env.FilePath)
                && new FileInfo(env.FilePath).Length > 0)
            {
                var validatedVideoPath = LocalVideoPathValidator.ValidateLocalVideoPath(env.FilePath);
                return new ResolvedMediaInput(artifactId, validatedVideoPath, requestedRole);
            }

            throw new InvalidOperationException(
                $"Artifact {artifactId:D} does not have a readable '{requestedRole}' image blob on disk.");
        }
    }
}
