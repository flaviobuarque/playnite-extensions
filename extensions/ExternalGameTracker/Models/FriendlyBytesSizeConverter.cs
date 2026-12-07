using System;
using System.Globalization;
using System.Windows.Data;

namespace ExternalGameTracker.Models
{
    /// <summary>
    /// Formats a byte count into a compact human-readable size string (up to 1 decimal place, dot separator).
    /// </summary>
    public class FriendlyBytesSizeConverter : IValueConverter
    {
        private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (!TryGetBytes(value, out ulong bytes))
            {
                return string.Empty;
            }

            if (bytes == 0)
            {
                return "0 B";
            }

            double size = bytes;
            int unitIndex = 0;
            while (size >= 1024.0 && unitIndex < Units.Length - 1)
            {
                size /= 1024.0;
                unitIndex++;
            }

            if (unitIndex == 0)
            {
                return $"{bytes} {Units[0]}";
            }

            // Promote unit if rounding to 1 decimal pushes 1023.96+ up to 1024
            double rounded = Math.Round(size, 1, MidpointRounding.AwayFromZero);
            if (rounded >= 1024.0 && unitIndex < Units.Length - 1)
            {
                rounded = Math.Round(rounded / 1024.0, 1, MidpointRounding.AwayFromZero);
                unitIndex++;
            }

            return $"{rounded.ToString("0.#", CultureInfo.InvariantCulture)} {Units[unitIndex]}";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }

        private static bool TryGetBytes(object value, out ulong bytes)
        {
            if (value == null)
            {
                bytes = 0;
                return false;
            }

            if (value is ulong u)
            {
                bytes = u;
                return true;
            }

            return ulong.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes);
        }
    }
}
