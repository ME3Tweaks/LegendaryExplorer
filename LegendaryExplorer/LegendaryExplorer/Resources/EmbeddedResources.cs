using System;
using System.IO;
using System.Reflection;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace LegendaryExplorer.Resources
{
    public static class EmbeddedResources
    {
        private static Assembly Assembly => typeof(EmbeddedResources).GetTypeInfo().Assembly;

        private static string GetResourceString(string location)
        {
            using Stream resourceStream = Assembly.GetManifestResourceStream(location);
            if (resourceStream is null)
            {
                throw new ArgumentException($"Could not load {location}", nameof(location));
            }
            using var reader = new StreamReader(resourceStream);
            return reader.ReadToEnd();
        }

        public static byte[] KismetFont
        {
            get
            {
                const string resourceLocation = "LegendaryExplorer.Resources.Fonts.KismetFont.ttf";
                var tmpStream = new MemoryStream();
                using Stream resourceStream = Assembly.GetManifestResourceStream(resourceLocation);
                if (resourceStream is null)
                {
                    throw new Exception($"Could not load {resourceLocation}");
                }
                resourceStream.CopyTo(tmpStream);
                return tmpStream.ToArray();
            }
        }

        public static string StandardShader => GetResourceString("LegendaryExplorer.Resources.StandardShader.hlsl");

        public static string LevelEditorShader => GetResourceString("LegendaryExplorer.Resources.LevelEditorShader.hlsl");

        public static string TextureShader => GetResourceString("LegendaryExplorer.Resources.TextureShader.hlsl");

        public static Stream GetMaterialPreviewBackdropStream()
        {
            const string resourceLocation = "LegendaryExplorer.Resources.Images.MaterialPreviewBackdrop.jpg";
            return Assembly.GetManifestResourceStream(resourceLocation)
                ?? throw new InvalidOperationException($"Could not load {resourceLocation}");
        }

        private static IHighlightingDefinition _hlslSyntaxDefinition;
        public static IHighlightingDefinition HlslSyntaxDefinition
        {
            get
            {
                return _hlslSyntaxDefinition ??= LoadHighlightingDefinition();

                static IHighlightingDefinition LoadHighlightingDefinition()
                {
                    const string resourceLocation = "LegendaryExplorer.Resources.HLSL.xshd";
                    using Stream resourceStream = Assembly.GetManifestResourceStream(resourceLocation);
                    if (resourceStream is null)
                    {
                        throw new Exception($"Could not load {resourceLocation}");
                    }
                    using var reader = XmlReader.Create(resourceStream);
                    return HighlightingLoader.Load(reader, HighlightingManager.Instance);
                }
            }
        }
    }
}
