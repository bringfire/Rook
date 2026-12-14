using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Rook.Services.Vision.Video.Framing;

namespace Rook.Services.Vision.Video
{
    internal sealed class OmniPreparedContent : GooglePreparedContent
    {
        public OmniPreparedContent(VideoGenerationRequest request, VideoPreparedMediaSnapshot media,
            VideoPreparationLease phase, CancellationToken ct, string? sourceUri = null)
            : base(request, media, phase, ct)
        {
            try
            {
                // Use explicit tasks so edit and extension cannot be mistaken for
                // a request to generate a different clip from a reference video.
                var task = request.Mode switch
                {
                    VideoMode.T2V when media.Slots.Count > 0 => "reference_to_video",
                    VideoMode.T2V => "text_to_video",
                    VideoMode.I2V or VideoMode.Interp => "image_to_video",
                    VideoMode.Edit => "edit",
                    VideoMode.Extend => "extend",
                    _ => throw new ArgumentException("Unsupported Omni mode."),
                };
                var format = new JsonObject
                {
                    ["type"] = "video", ["resolution"] = request.Resolution, ["delivery"] = "uri",
                };
                if (request.Mode != VideoMode.Edit)
                    format["duration"] = request.DurationSeconds.ToString(CultureInfo.InvariantCulture) + "s";
                if (request.Mode is not (VideoMode.Edit or VideoMode.Extend))
                    format["aspect_ratio"] = request.AspectRatio;

                Text("{\"model\":" + JsonSerializer.Serialize(request.Model)
                    + ",\"background\":true,\"store\":true,\"stream\":false,\"response_format\":" + format.ToJsonString()
                    + ",\"generation_config\":{\"video_config\":{\"task\":" + JsonSerializer.Serialize(task) + "}},\"input\":[");
                foreach (var slot in media.Slots)
                {
                    if (slot.Role == "source_video" && sourceUri != null)
                    {
                        Text("{\"type\":\"video\",\"uri\":" + JsonSerializer.Serialize(sourceUri) + "},");
                        continue;
                    }
                    var type = slot.Role == "source_video" ? "video" : "image";
                    Text("{\"type\":\"" + type + "\",\"mime_type\":" + JsonSerializer.Serialize(slot.MimeType) + ",\"data\":\"");
                    Base64(slot);
                    Text("\"},");
                }
                Text("{\"type\":\"text\",\"text\":" + JsonSerializer.Serialize(request.Prompt) + "}]}");
            }
            catch { Dispose(); throw; }
        }
    }
}
