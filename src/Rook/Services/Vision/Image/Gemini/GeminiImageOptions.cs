using Rook.Services.Vision.Generation;

namespace Rook.Services.Vision.Image.Gemini
{
    public sealed class GeminiImageOptions : ProviderOptions
    {
        public GeminiImageOptions(string? background = null, string? outputFormat = null,
            string? thinkingLevel = null, int? numLayers = null)
        {
            Background = background;
            OutputFormat = outputFormat;
            ThinkingLevel = thinkingLevel;
            NumLayers = numLayers;
        }

        public string? Background { get; }
        public string? OutputFormat { get; }
        public string? ThinkingLevel { get; }
        public int? NumLayers { get; }
        internal int LayerCount => NumLayers ?? 4;
        internal string MimeType => OutputFormat == "jpeg" ? "image/jpeg" : "image/png";
    }
}
