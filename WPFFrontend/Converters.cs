using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WPFFrontend
{
    public class SpellRowsConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => (value as IEnumerable<BGOverlay.SpellIconEntry>)?.Chunk(3).ToArray();

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public class GameExecutableIconConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string executable || !System.IO.File.Exists(executable)) return null;
            try
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(executable);
                if (icon == null) return null;
                var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            catch (ArgumentException) { return null; }
            catch (System.IO.IOException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a System.Drawing.Bitmap (as returned by the game-resource readers, e.g. a
    /// spell's icon) into a WPF ImageSource for direct XAML binding - the manual
    /// CreateBitmapSourceFromHBitmap dance already happens a few times in EnemyControl.xaml.cs's
    /// code-behind for buff/weapon icons; this centralizes it for the per-spell icon list so it
    /// can bind straight from a SpellIconEntry.Icon without code-behind conversion.
    /// Returns null for a null Bitmap, which NullToVisibilityConverter uses to hide the icon
    /// slot entirely rather than drawing a placeholder.
    /// </summary>
    public class BitmapToImageSourceConverter : IValueConverter
    {
        internal BitmapSource BuffIcon(System.Drawing.Bitmap bitmap, BitmapSource fallback)
        {
            try
            {
                return (BitmapSource)Convert(bitmap, typeof(BitmapSource), null, null) ?? fallback;
            }
            catch (Exception ex)
            {
                BGOverlay.Logger.Error("Could not convert buff icon", ex);
                return fallback;
            }
        }

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not System.Drawing.Bitmap bitmap)
                return null;

            var hBitmap = bitmap.GetHbitmap();
            try
            {
                var image = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(bitmap.Width, bitmap.Height));
                image.Freeze();
                return image;
            }
            finally
            {
                // GetHbitmap() allocates a new unmanaged GDI bitmap handle every call - it isn't
                // tracked/freed by CreateBitmapSourceFromHBitmap, so it has to be deleted here or
                // it leaks for the lifetime of the process.
                DeleteObject(hBitmap);
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public class InkIconConverter : IMultiValueConverter
    {
        private static readonly ConditionalWeakTable<System.Drawing.Bitmap, BitmapSource> featIcons = new();
        private static readonly BitmapToImageSourceConverter bitmapConverter = new();

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values[0] is not BGOverlay.SpellIconEntry entry || entry.Icon == null) return null;
            if (entry.IsFeat) return featIcons.GetValue(entry.Icon, CreateFeatInk);
            var icon = (BitmapSource)bitmapConverter.Convert(entry.Icon, targetType, parameter, culture);
            return values[1] is true ? BuffControl.CreateInkIcon(icon) : icon;
        }

        internal static BitmapSource CreateFeatInk(System.Drawing.Bitmap icon)
        {
            // Both feat atlases use a five-pixel bevel on a 56-pixel tile.
            int inset = Math.Min(icon.Width, icon.Height) * 5 / 56;
            int width = icon.Width - 2 * inset, height = icon.Height - 2 * inset;
            int stride = width * 4;
            var pixels = new byte[height * stride];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var color = icon.GetPixel(x + inset, y + inset);
                double luminance = .2126 * color.R + .7152 * color.G + .0722 * color.B;
                // Dark navy is paper. Preserve soft stroke edges as partial ink coverage.
                double coverage = Math.Clamp((luminance - 26) / (220 - 26), 0, 1);
                int i = y * stride + x * 4;
                pixels[i] = 8;
                pixels[i + 1] = 15;
                pixels[i + 2] = 28;
                pixels[i + 3] = (byte)Math.Round(color.A * Math.Pow(coverage, .8));
            }
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            image.Freeze();
            return image;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Visibility.Collapsed for a null value, Visibility.Visible otherwise - used to hide an
    /// icon <see cref="System.Windows.Controls.Image"/> entirely (rather than rendering an
    /// empty slot) when the bound resource has no icon.
    /// </summary>
    public class NullToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value == null ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Visibility.Collapsed for true, Visibility.Visible for false - used to hide the trailing
    /// comma after the last spell in a SpellImmunityLine's icon/name list (SpellIconEntry.IsLast).
    /// </summary>
    public class InverseBooleanToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Visibility.Collapsed for a null or empty string, Visibility.Visible otherwise - used to
    /// hide the Pockets FlagsText line entirely (rather than leaving a blank line still taking
    /// up its own row height) when there's no flag text to show.
    /// </summary>
    public class EmptyStringToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// A PocketItemEntry.Count of 2 or more becomes " x{count}" (e.g. " x3"); 1 or less becomes
    /// an empty string, so a single copy of an item shows no suffix at all. Not localized - "x"
    /// as a multiplication/quantity marker reads the same in every language this radar ships.
    /// </summary>
    public class PocketCountToSuffixConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is int count && count > 1 ? $" x{count}" : "";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
