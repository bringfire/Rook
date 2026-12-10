using System;
using System.Globalization;
using System.Text.Json;
using GH_IO.Serialization;
using Grasshopper.Kernel.Types;

namespace Rook.GhMedia.Tokens
{
    public sealed class CameraTokenGoo : GH_Goo<CameraToken>
    {
        public CameraTokenGoo()
        {
        }

        public CameraTokenGoo(CameraToken token) : base(token)
        {
        }

        public override bool IsValid => Value != null && !string.IsNullOrWhiteSpace(Value.Hash);
        public override string TypeName => "Rook Camera";
        public override string TypeDescription => "Canonical detached Rook camera specification.";

        public override IGH_Goo Duplicate()
            => Value == null ? new CameraTokenGoo() : new CameraTokenGoo(Value with { });

        public override string ToString()
        {
            if (Value == null) return "<empty camera token>";
            var shortHash = Value.Hash.Length > 8 ? Value.Hash[..8] : Value.Hash;
            var label = string.IsNullOrWhiteSpace(Value.Name) ? Value.Projection : Value.Name;
            return string.Create(CultureInfo.InvariantCulture,
                $"Camera [{shortHash}] {label} ({Value.LensMm:0.#}mm)");
        }

        public override bool CastTo<Q>(ref Q target)
        {
            if (Value == null) return false;

            if (typeof(Q).IsAssignableFrom(typeof(CameraToken)))
            {
                target = (Q)(object)Value;
                return true;
            }

            if (typeof(Q) == typeof(CameraTokenGoo))
            {
                target = (Q)(object)this;
                return true;
            }

            if (typeof(Q) == typeof(GH_Point))
            {
                target = (Q)(object)new GH_Point(new Rhino.Geometry.Point3d(Value.LocationX, Value.LocationY, Value.LocationZ));
                return true;
            }

            if (typeof(Q) == typeof(GH_Vector))
            {
                target = (Q)(object)new GH_Vector(new Rhino.Geometry.Vector3d(Value.DirectionX, Value.DirectionY, Value.DirectionZ));
                return true;
            }

            if (typeof(Q) == typeof(GH_String))
            {
                target = (Q)(object)new GH_String(ToString());
                return true;
            }

            if (typeof(Q) == typeof(string))
            {
                target = (Q)(object)ToString();
                return true;
            }

            return false;
        }

        public override bool CastFrom(object source)
        {
            switch (source)
            {
                case CameraToken token:
                    Value = token;
                    return true;
                case CameraTokenGoo goo when goo.Value != null:
                    Value = goo.Value;
                    return true;
                default:
                    return false;
            }
        }

        public override bool Write(GH_IWriter writer)
        {
            if (Value == null)
            {
                writer.SetBoolean("HasValue", false);
                return true;
            }

            writer.SetBoolean("HasValue", true);
            writer.SetString("CameraJson", JsonSerializer.Serialize(Value));
            return true;
        }

        public override bool Read(GH_IReader reader)
        {
            if (!reader.ItemExists("HasValue") || !reader.GetBoolean("HasValue"))
            {
                Value = null!;
                return true;
            }

            if (reader.ItemExists("CameraJson"))
            {
                var json = reader.GetString("CameraJson");
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var parsed = JsonSerializer.Deserialize<CameraToken>(json);
                    if (parsed != null)
                    {
                        Value = parsed;
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
