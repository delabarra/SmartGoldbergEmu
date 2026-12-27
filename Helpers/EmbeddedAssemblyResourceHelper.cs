using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;

namespace SmartGoldbergEmu.Helpers
{
    // Resolve manifest resources by file-name suffix (SmartGoldbergEmu.Resources.*.file.ext).
    internal static class EmbeddedAssemblyResourceHelper
    {
        public static Stream OpenStream(Assembly assembly, string resourceFileName)
        {
            if (assembly == null || string.IsNullOrWhiteSpace(resourceFileName))
                return null;

            string suffix = resourceFileName.Trim();
            string resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (resourceName == null)
                return null;

            return assembly.GetManifestResourceStream(resourceName);
        }

        public static Stream OpenStream(Type anchorType, string resourceFileName)
        {
            return anchorType == null ? null : OpenStream(anchorType.Assembly, resourceFileName);
        }

        public static bool TryLoadBitmap(Type anchorType, string resourceFileName, out Bitmap bitmap)
        {
            bitmap = null;
            using (Stream stream = OpenStream(anchorType, resourceFileName))
            {
                if (stream == null)
                    return false;

                bitmap = new Bitmap(stream);
                return true;
            }
        }

        public static bool TryLoadIcon(Type anchorType, string resourceFileName, out Icon icon)
        {
            icon = null;
            using (Stream stream = OpenStream(anchorType, resourceFileName))
            {
                if (stream == null)
                    return false;

                using (Icon fromStream = new Icon(stream))
                {
                    icon = (Icon)fromStream.Clone();
                }

                return true;
            }
        }

        public static bool ContainsResource(Assembly assembly, string resourceFileName)
        {
            if (assembly == null || string.IsNullOrWhiteSpace(resourceFileName))
                return false;

            string suffix = resourceFileName.Trim();
            return assembly.GetManifestResourceNames()
                .Any(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }
    }
}