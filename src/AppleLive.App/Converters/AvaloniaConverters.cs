using System.Globalization;
using System.Runtime.InteropServices;
using AppleLive.Core.Models;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AppleLive.App.Converters;

public sealed class ThumbPathToBitmapConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class DecodeResultToBitmapConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ImageDecodeResult { IsSuccess: true, Bgra32Pixels: not null } res ||
            res.Width <= 0 || res.Height <= 0)
        {
            return null;
        }

        var wb = new WriteableBitmap(
            new PixelSize(res.Width, res.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        using var fb = wb.Lock();
        var rowCopyBytes = Math.Min(res.Stride, fb.RowBytes);
        for (var y = 0; y < res.Height; y++)
        {
            Marshal.Copy(res.Bgra32Pixels, y * res.Stride, fb.Address + y * fb.RowBytes, rowCopyBytes);
        }

        return wb;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EqualityToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return false;
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class CountGreaterThanZeroConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int c && c > 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NullOrEmptyToBoolConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            _ => true
        };
        return Invert ? !hasValue : hasValue;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ThemeLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString() switch
        {
            "Dark" => "深色",
            "Light" => "浅色",
            _ => "跟随系统"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EngineStateDotBrushConverter : IValueConverter
{
    private static readonly IBrush ReadyBrush = SolidColorBrush.Parse("#30D158");
    private static readonly IBrush ReusedBrush = SolidColorBrush.Parse("#0A84FF");
    private static readonly IBrush WarnBrush = SolidColorBrush.Parse("#FF9F0A");
    private static readonly IBrush ErrorBrush = SolidColorBrush.Parse("#FF453A");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is EngineState state)
        {
            return state switch
            {
                EngineState.Ready => ReadyBrush,
                EngineState.ExternalReused => ReusedBrush,
                EngineState.Error => ErrorBrush,
                _ => WarnBrush
            };
        }

        if (value is bool b)
        {
            return b ? ReadyBrush : WarnBrush;
        }

        return WarnBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
