using System;
using System.Collections.Generic;
using System.IO;
using Rook.GhMedia.Client;

namespace Rook.GhMedia.Tokens
{
    public enum MediaKind
    {
        Image = 0,
        Mask = 1,
        Video = 2,
        Model3D = 3,
    }

    /// <summary>
    /// Immutable token carried on Rook.GhMedia Grasshopper wires.
    /// Carries both planned identity (RecipeHash, ModelId, EstimatedCostUsd)
    /// and materialized Rook ArtifactStore state (ArtifactId, Role, RolePaths).
    /// </summary>
    public sealed record MediaToken(
        MediaKind Kind,
        string RecipeHash,
        Guid? ArtifactId = null,
        string Role = "image",
        string? ArtifactKind = null,
        string? FilePath = null,
        string? PreviewImagePath = null,
        IReadOnlyDictionary<string, string>? RolePaths = null,
        IReadOnlyList<Guid>? ParentArtifactIds = null,
        string? ModelId = null,
        decimal? EstimatedCostUsd = null,
        string? Summary = null,
        string? ExpectedCacheKey = null)
    {
        public string? Provider { get; init; }
        public string? ContentSha256 { get; init; }

        internal string StatusWithProvider(string status) =>
            string.IsNullOrWhiteSpace(Provider) ? status : $"{status} · {Provider}";

        public bool IsMaterialized => ArtifactId.HasValue && ArtifactId.Value != Guid.Empty;

        public string GetPlannedCacheLookupKey()
            => !string.IsNullOrWhiteSpace(ExpectedCacheKey) ? ExpectedCacheKey! : RecipeHash;

        public IReadOnlyDictionary<string, string> EffectiveRolePaths =>
            RolePaths ?? EmptyRoles;

        public IReadOnlyList<Guid> EffectiveParentIds =>
            ParentArtifactIds ?? Array.Empty<Guid>();

        private static readonly IReadOnlyDictionary<string, string> EmptyRoles =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public bool HasRole(string role)
        {
            if (EffectiveRolePaths.ContainsKey(role))
                return true;
            return string.Equals(Role, role, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(FilePath);
        }

        public string? GetPathForRole(string role)
        {
            if (EffectiveRolePaths.TryGetValue(role, out var path) && !string.IsNullOrWhiteSpace(path))
                return path;
            if (string.Equals(Role, role, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(FilePath))
                return FilePath;
            return null;
        }

        public MediaToken WithRole(string role, MediaKind? kindOverride = null)
        {
            bool sameRole = string.Equals(Role, role, StringComparison.Ordinal);
            var path = GetPathForRole(role);
            if (!sameRole && path == null)
            {
                return this with
                {
                    Kind = kindOverride ?? Kind,
                    Role = role,
                    FilePath = null,
                    PreviewImagePath = null,
                };
            }

            return this with
            {
                Kind = kindOverride ?? Kind,
                Role = role,
                FilePath = path ?? FilePath,
                PreviewImagePath = kindOverride == MediaKind.Image || Kind == MediaKind.Image || Kind == MediaKind.Mask
                    ? (path ?? PreviewImagePath)
                    : PreviewImagePath,
            };
        }

        // The component emits image outputs by role, independently of the thumbnail.
        internal MediaToken WithoutMissingPreview()
        {
            var roles = new Dictionary<string, string>(EffectiveRolePaths, StringComparer.Ordinal);
            if (!File.Exists(GetPathForRole("poster"))) roles.Remove("poster");
            if (!File.Exists(GetPathForRole("start_frame"))) roles.Remove("start_frame");
            roles.TryGetValue("start_frame", out var start);
            return this with { PreviewImagePath = start, RolePaths = roles };
        }

        public MediaToken WithStrippedLocalPaths()
        {
            var strippedRoles = RolePaths == null
                ? null
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (strippedRoles != null && RolePaths != null)
            {
                foreach (var k in RolePaths.Keys)
                    strippedRoles[k] = string.Empty;
            }

            bool redactSummary = (ArtifactId == null && string.Equals(ArtifactKind, "imported_video", StringComparison.OrdinalIgnoreCase))
                || (!IsMaterialized && string.IsNullOrWhiteSpace(ContentSha256) && !string.IsNullOrWhiteSpace(FilePath));

            return this with
            {
                FilePath = null,
                PreviewImagePath = null,
                RolePaths = strippedRoles,
                Summary = redactSummary ? null : Summary,
            };
        }

        public static MediaToken FromArtifactEnvelope(
            ArtifactEnvelopeDto envelope,
            MediaKind kind,
            string recipeHash,
            string? primaryRole = null,
            string? modelId = null,
            decimal? estimatedCostUsd = null,
            string? summary = null)
        {
            var role = primaryRole ?? (kind == MediaKind.Video ? "video" : "image");
            bool hasExplicitRolePath = envelope.RolePaths.TryGetValue(role, out var rolePath);
            // If primaryRole was explicitly requested (e.g., "end_frame"), do NOT fall back to
            // envelope.FilePath (which could be the primary MP4) when that role is missing.
            var primaryPath = primaryRole != null
                ? (hasExplicitRolePath ? rolePath : null)
                : (hasExplicitRolePath ? rolePath : envelope.FilePath);

            string? previewPath = null;
            if (kind == MediaKind.Video)
            {
                // Poster is display-only thumbnail; fall back to start_frame if poster absent.
                if (envelope.RolePaths.TryGetValue("poster", out var poster))
                    previewPath = poster;
                else if (envelope.RolePaths.TryGetValue("start_frame", out var start))
                    previewPath = start;
            }
            else
            {
                previewPath = primaryPath;
            }

            return new MediaToken(
                Kind: kind,
                RecipeHash: recipeHash,
                ArtifactId: envelope.ArtifactId,
                Role: role,
                ArtifactKind: envelope.Kind,
                FilePath: primaryPath,
                PreviewImagePath: previewPath,
                RolePaths: envelope.RolePaths,
                ParentArtifactIds: envelope.ParentIds,
                ModelId: modelId,
                EstimatedCostUsd: estimatedCostUsd,
                Summary: summary)
            {
                Provider = envelope.Metadata.GetValueOrDefault("effective_provider")
                    ?? envelope.Metadata.GetValueOrDefault("provider"),
            };
        }
    }
}
