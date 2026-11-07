using StudySub.Captions.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace StudySub.Captions;

/// <summary>Theme-only edge artwork. It never participates in input or changes child layout.</summary>
public sealed class DecoratedBorder : Border
{
    public static readonly DependencyProperty ThemeProperty = DependencyProperty.Register(
        nameof(Theme), typeof(UiThemeChoice), typeof(DecoratedBorder),
        new FrameworkPropertyMetadata(UiThemeChoice.GrayLight, FrameworkPropertyMetadataOptions.AffectsRender));
    public UiThemeChoice Theme { get => (UiThemeChoice)GetValue(ThemeProperty); set => SetValue(ThemeProperty, value); }
    public bool Shell { get; set; }

    public DecoratedBorder() => SetResourceReference(ThemeProperty, "ActiveUiTheme");

    private static readonly Geometry Scroll = Geometry.Parse("M 0,32 L 0,8 Q 0,0 8,0 L 32,0 M 4,25 C 4,17 16,20 13,10 C 9,1 2,9 8,12 C 12,14 20,7 25,4 M 5,31 Q 8,23 14,24 M 31,5 Q 23,8 24,14 M 2,2 L 6,6");
    private static readonly Geometry Butterfly = Geometry.Parse("M 0,0 C -10,-17 -23,-15 -18,-5 C -16,0 -6,3 -1,3 C -12,2 -16,12 -9,12 C -3,12 -1,7 0,3 C 1,7 3,12 9,12 C 16,12 12,2 1,3 C 6,3 16,0 18,-5 C 23,-15 10,-17 0,0 Z");
    private static readonly string[] Heart = ["01100110", "11111111", "11111111", "11111111", "01111110", "00111100", "00011000"];
    private static SolidColorBrush Brush(string color) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); b.Freeze(); return b; }
    private static readonly Brush Copper = Brush("#BB8270"), Red = Brush("#9F233F"), Pink = Brush("#EF97D0"), PalePink = Brush("#FFDCED"), Lilac = Brush("#A57CC0");

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (Theme is not (UiThemeChoice.CrimsonTrial or UiThemeChoice.ElectricHeart) || ActualWidth < 50 || ActualHeight < 50) return;
        var crimson = Theme == UiThemeChoice.CrimsonTrial;
        var pen = new Pen(crimson ? Copper : Pink, 1);
        var inset = Shell ? 5 : 3;
        var rect = new Rect(inset, inset, ActualWidth - inset * 2, ActualHeight - inset * 2);
        dc.DrawRoundedRectangle(null, pen, rect, crimson ? 2 : 7, crimson ? 2 : 7);
        if (Shell) dc.DrawRectangle(null, new Pen(crimson ? Red : PalePink, 1), new Rect(9, 9, ActualWidth - 18, ActualHeight - 18));
        foreach (var (x, y, sx, sy) in new[] { (rect.Left, rect.Top, 1d, 1d), (rect.Right, rect.Top, -1d, 1d), (rect.Left, rect.Bottom, 1d, -1d), (rect.Right, rect.Bottom, -1d, -1d) })
        {
            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new ScaleTransform(sx, sy));
            if (crimson)
            {
                dc.PushTransform(new ScaleTransform(Shell ? 1 : .48, Shell ? 1 : .48));
                dc.DrawGeometry(null, pen, Scroll);
                dc.Pop();
            }
            else
            {
                DrawHeart(dc, 2, 2, Shell ? 1.8 : 1.1);
                if (Shell) for (var i = 28; i < 88; i += 12) dc.DrawRectangle(Pink, null, new Rect(i, 2, 3, 3));
            }
            dc.Pop(); dc.Pop();
        }
        if (!Shell) return;
        if (crimson)
        {
            dc.PushTransform(new TranslateTransform(117, 84));
            dc.PushTransform(new RotateTransform(-22));
            dc.DrawGeometry(Red, new Pen(Copper, .6), Butterfly);
            dc.Pop(); dc.Pop();
        }
        else
        {
            // Pixel lace lives in the 15 px margin, outside all text and controls.
            for (var x = 30d; x < ActualWidth - 25; x += 24)
            {
                foreach (var y in new[] { 8d, ActualHeight - 17 })
                {
                    dc.DrawRectangle(PalePink, null, new Rect(x, y, 20, 3));
                    dc.DrawRectangle(Pink, null, new Rect(x + 3, y + 3, 14, 3));
                    dc.DrawRectangle(PalePink, null, new Rect(x + 6, y + 6, 8, 3));
                    dc.DrawRectangle(Lilac, null, new Rect(x + 9, y + 3, 2, 2));
                }
            }
        }
    }

    private static void DrawHeart(DrawingContext dc, double x, double y, double pixel)
    {
        for (var row = 0; row < Heart.Length; row++)
            for (var col = 0; col < Heart[row].Length; col++)
                if (Heart[row][col] == '1') dc.DrawRectangle(row < 2 ? PalePink : Pink, null, new Rect(x + col * pixel, y + row * pixel, pixel, pixel));
    }
}
