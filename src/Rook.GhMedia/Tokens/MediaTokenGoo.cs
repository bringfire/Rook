using System;
using System.Collections.Generic;
using System.Text.Json;
using GH_IO.Serialization;
using Grasshopper.Kernel.Types;

namespace Rook.GhMedia.Tokens
{
    public class MediaTokenGoo : GH_Goo<MediaToken>
    {
        public MediaTokenGoo()
        {
        }

        public MediaTokenGoo(MediaToken token) : base(token)
        {
        }

        public override bool IsValid => Value != null && !string.IsNullOrWhiteSpace(Value.RecipeHash);
        public override string TypeName => Value?.Kind.ToString() ?? "MediaToken";
        public override string TypeDescription => "Rook generative media token (planned recipe hash + optional Rook ArtifactStore handle).";

        public override IGH_Goo Duplicate()
        {
            if (Value == null) return CreateTyped(null);
            return CreateTyped(Value);
        }

        protected virtual MediaTokenGoo CreateTyped(MediaToken? token)
        {
            if (token == null) return new MediaTokenGoo();
            return Wrap(token);
        }

        public static MediaTokenGoo Wrap(MediaToken token) => token.Kind switch
        {
            MediaKind.Image => new ImageTokenGoo(token),
            MediaKind.Mask => new MaskTokenGoo(token),
            MediaKind.Video => new VideoTokenGoo(token),
            MediaKind.Model3D => new Model3DTokenGoo(token),
            _ => new MediaTokenGoo(token),
        };

        public override string ToString()
        {
            if (Value == null) return "<empty media token>";
            var shortHash = Value.RecipeHash.Length > 8 ? Value.RecipeHash[..8] : Value.RecipeHash;
            var status = Value.IsMaterialized
                ? $"{Value.ArtifactId!.Value.ToString("D")[..8]} ({Value.Role})"
                : "unmaterialized";
            return $"{Value.Kind} [{shortHash}] {status}";
        }

        public override bool CastTo<Q>(ref Q target)
        {
            if (Value == null) return false;

            if (typeof(Q).IsAssignableFrom(typeof(MediaToken)))
            {
                target = (Q)(object)Value;
                return true;
            }

            if (typeof(Q) == typeof(MediaTokenGoo))
            {
                target = (Q)(object)this;
                return true;
            }

            if (typeof(Q) == typeof(ImageTokenGoo) && (Value.Kind == MediaKind.Image || Value.Kind == MediaKind.Mask))
            {
                target = (Q)(object)new ImageTokenGoo(Value);
                return true;
            }

            if (typeof(Q) == typeof(MaskTokenGoo) && (Value.Kind == MediaKind.Mask || Value.Kind == MediaKind.Image))
            {
                target = (Q)(object)new MaskTokenGoo(Value with { Kind = MediaKind.Mask });
                return true;
            }

            if (typeof(Q) == typeof(VideoTokenGoo) && Value.Kind == MediaKind.Video)
            {
                target = (Q)(object)new VideoTokenGoo(Value);
                return true;
            }

            if (typeof(Q) == typeof(GH_String))
            {
                var str = Value.FilePath ?? Value.ArtifactId?.ToString("D") ?? Value.RecipeHash;
                target = (Q)(object)new GH_String(str);
                return true;
            }

            if (typeof(Q) == typeof(string))
            {
                target = (Q)(object)(Value.FilePath ?? Value.ArtifactId?.ToString("D") ?? Value.RecipeHash);
                return true;
            }

            return false;
        }

        public override bool CastFrom(object source)
        {
            switch (source)
            {
                case MediaToken token:
                    Value = token;
                    return true;
                case MediaTokenGoo goo when goo.Value != null:
                    Value = goo.Value;
                    return true;
                case GH_String ghStr:
                    return TryFromString(ghStr.Value);
                case string s:
                    return TryFromString(s);
                default:
                    return false;
            }
        }

        private bool TryFromString(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var trimmed = text!.Trim();
            if (Guid.TryParseExact(trimmed, "D", out var id) && id != Guid.Empty)
            {
                var isVideo = this is VideoTokenGoo;
                Value = new MediaToken(isVideo ? MediaKind.Video : MediaKind.Image, RecipeHasher.Compute("external_artifact",
                    new Dictionary<string, object?> { ["artifact_id"] = id.ToString("D") }),
                    ArtifactId: id,
                    Role: isVideo ? "video" : "image");
                return true;
            }
            return false;
        }

        public override bool Write(GH_IWriter writer)
        {
            if (Value == null)
            {
                writer.SetBoolean("HasValue", false);
                return true;
            }
            writer.SetBoolean("HasValue", true);
            writer.SetString("TokenJson", JsonSerializer.Serialize(Value.WithStrippedLocalPaths()));
            return true;
        }

        public override bool Read(GH_IReader reader)
        {
            if (!reader.ItemExists("HasValue") || !reader.GetBoolean("HasValue"))
            {
                Value = null!;
                return true;
            }

            if (reader.ItemExists("TokenJson"))
            {
                var json = reader.GetString("TokenJson");
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var parsed = JsonSerializer.Deserialize<MediaToken>(json);
                    if (parsed != null)
                    {
                        Value = parsed.WithStrippedLocalPaths();
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public sealed class ImageTokenGoo : MediaTokenGoo
    {
        public ImageTokenGoo() { }
        public ImageTokenGoo(MediaToken token) : base(token) { }
        public override string TypeName => "ImageToken";
        public override string TypeDescription => "Rook image artifact token.";
        protected override MediaTokenGoo CreateTyped(MediaToken? token)
            => token == null ? new ImageTokenGoo() : new ImageTokenGoo(token);
    }

    public sealed class MaskTokenGoo : MediaTokenGoo
    {
        public MaskTokenGoo() { }
        public MaskTokenGoo(MediaToken token) : base(token) { }
        public override string TypeName => "MaskToken";
        public override string TypeDescription => "Rook geometric/raster mask token.";
        protected override MediaTokenGoo CreateTyped(MediaToken? token)
            => token == null ? new MaskTokenGoo() : new MaskTokenGoo(token);
    }

    public sealed class VideoTokenGoo : MediaTokenGoo
    {
        public VideoTokenGoo() { }
        public VideoTokenGoo(MediaToken token) : base(token) { }
        public override string TypeName => "VideoToken";
        public override string TypeDescription => "Rook generated video artifact token with poster/start/end sidecars.";
        protected override MediaTokenGoo CreateTyped(MediaToken? token)
            => token == null ? new VideoTokenGoo() : new VideoTokenGoo(token);
    }

    public sealed class Model3DTokenGoo : MediaTokenGoo
    {
        public Model3DTokenGoo() { }
        public Model3DTokenGoo(MediaToken token) : base(token) { }
        public override string TypeName => "Model3DToken";
        public override string TypeDescription => "Rook 3D reconstruction asset token.";
        protected override MediaTokenGoo CreateTyped(MediaToken? token)
            => token == null ? new Model3DTokenGoo() : new Model3DTokenGoo(token);
    }
}
