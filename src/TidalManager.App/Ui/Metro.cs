using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using TidalManager.App.Services;

namespace TidalManager.App.Ui;

public enum Tone { Main, Quiet, Faint, Accent }

// Building blocks of the Metro look: oversized light Segoe UI, outlined circles, square artwork.
internal static class Metro
{
    public const double Gutter = 44;

    public static Style Resource(string key) => (Style)Application.Current.Resources[key];

    public static TextBlock Text(string value, double size, Tone tone = Tone.Main, int spacing = 0, bool wrap = false)
    {
        var block = new TextBlock
        {
            Text = value, FontSize = size,
            Style = Resource(tone switch { Tone.Quiet => "QuietText", Tone.Faint => "FaintText", Tone.Accent => "AccentText", _ => "MainText" }),
            FontFamily = new FontFamily(size >= 30 ? "Segoe UI Light" : size >= 20 ? "Segoe UI Semilight" : "Segoe UI"),
            CharacterSpacing = spacing == 0 && size >= 40 ? -30 : spacing,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            OpticalMarginAlignment = size >= 40 ? OpticalMarginAlignment.TrimSideBearings : OpticalMarginAlignment.None,
            TextLineBounds = size >= 40 ? TextLineBounds.TrimToBaseline : TextLineBounds.Full
        };
        return block;
    }

    // Small caps label, Metro style: "LOSSLESS", "ALBUM".
    public static TextBlock Caps(string value, Tone tone = Tone.Quiet) =>
        Text(value.ToUpperInvariant(), 12, tone, 120);

    public static StackPanel Row(double spacing = 0, params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    public static StackPanel Column(double spacing = 0, params UIElement[] children)
    {
        var column = new StackPanel { Spacing = spacing };
        foreach (var child in children) column.Children.Add(child);
        return column;
    }

    // Outlined circle with a glyph, as in Windows Phone app bars and Zune's transport.
    public static Button Circle(string glyph, string name, Action action, double size = 42, bool accent = false)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = Math.Round(size * 0.4) },
            Width = size, Height = size, Padding = new Thickness(0), BorderThickness = new Thickness(size >= 60 ? 2 : 1.5),
            CornerRadius = new CornerRadius(size / 2), Style = Resource(accent ? "RoundAccentButton" : "RoundButton"),
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => action();
        ToolTipService.SetToolTip(button, name);
        AutomationProperties.SetName(button, name);
        return button;
    }

    public static void SetGlyph(Button circle, string glyph, string? name = null)
    {
        if (circle.Content is FontIcon icon) icon.Glyph = glyph;
        if (name is null) return;
        ToolTipService.SetToolTip(circle, name);
        AutomationProperties.SetName(circle, name);
    }

    // Square text button; the primary one is filled with the accent, as Jellyfin Metro's "play".
    public static Button Action(string label, Action action, bool primary = false, string? glyph = null)
    {
        object content = glyph is null ? label : Row(10, new FontIcon { Glyph = glyph, FontSize = 15 }, new TextBlock { Text = label });
        var button = new Button
        {
            Content = content, FontSize = 17, CornerRadius = new CornerRadius(0), Padding = new Thickness(18, 8, 18, 10),
            BorderThickness = new Thickness(0), MinWidth = 64
        };
        if (primary) button.Style = Resource("AccentButtonStyle");
        button.Click += (_, _) => action();
        AutomationProperties.SetName(button, label);
        return button;
    }

    // Lowercase text that acts as a link: pivot items, "see all".
    public static Button Link(string label, Action action, double size = 20, Tone tone = Tone.Main)
    {
        var text = Text(label, size, tone);
        var button = new Button { Content = text, Style = Resource("FlatButton"), Padding = new Thickness(0, 2, 0, 4) };
        button.Click += (_, _) => action();
        AutomationProperties.SetName(button, label);
        return button;
    }

    // Album art: placeholder colour with a glyph until the picture loads. No invented artwork.
    public static Grid Cover(string? source, string glyph = "", int decode = 320)
    {
        var grid = new Grid { Style = Resource("Placeholder") };
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 40, Opacity = 0.45 });
        if (Artwork.Image(source, decode) is { } picture)
        {
            var image = new Image { Source = picture, Stretch = Stretch.UniformToFill, Opacity = 0 };
            image.ImageOpened += (_, _) => Motion.FadeIn(image, 260);
            if (picture is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }) image.Opacity = 1;
            grid.Children.Add(image);
        }
        return grid;
    }

    // A square artwork tile with a title and caption under it. Tilts when pressed.
    public static Button Tile(string? artwork, string title, string caption, Action open, string glyph = "",
        Action<FrameworkElement>? context = null)
    {
        // Decoded at the largest size a hub tile reaches (405px), scaled for the display.
        var cover = Cover(artwork, glyph, 420);
        var name = Text(title, 17);
        name.Margin = new Thickness(0, 7, 0, 0);
        var sub = Text(caption, 13, Tone.Quiet);
        var stack = new StackPanel();
        stack.Children.Add(cover);
        stack.Children.Add(name);
        stack.Children.Add(sub);
        var button = new Button
        {
            Content = stack, Style = Resource("FlatButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top, Tag = cover
        };
        button.Click += (_, _) => open();
        Motion.Tilt(button);
        button.PointerEntered += (_, _) => cover.Opacity = 0.82;
        button.PointerExited += (_, _) => cover.Opacity = 1;
        AutomationProperties.SetName(button, $"{title}, {caption}");
        ToolTipService.SetToolTip(button, $"{title}\n{caption}");
        if (context is not null)
            button.ContextRequested += (_, args) => { context(button); args.Handled = true; };
        return button;
    }

    // An artist: a round picture with the name centred under it, as on the Zune.
    public static Button RoundTile(string? artwork, string title, Action open)
    {
        var circle = new Microsoft.UI.Xaml.Shapes.Ellipse { Style = null, Fill = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"] };
        if (Artwork.Image(artwork, 420) is { } picture)
            circle.Fill = new ImageBrush { ImageSource = picture, Stretch = Stretch.UniformToFill };
        var name = Text(title, 17);
        name.Margin = new Thickness(0, 10, 0, 0);
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var stack = new StackPanel();
        stack.Children.Add(circle);
        stack.Children.Add(name);
        var button = new Button
        {
            Content = stack, Style = Resource("FlatButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top, Tag = circle
        };
        button.Click += (_, _) => open();
        Motion.Tilt(button);
        button.PointerEntered += (_, _) => circle.Opacity = 0.82;
        button.PointerExited += (_, _) => circle.Opacity = 1;
        AutomationProperties.SetName(button, title);
        return button;
    }

    public static Border Line(double height = 1) => new() { Height = height, Style = Resource("TrackBar") };

    public static string Time(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    public static string Length(TimeSpan time) =>
        time.TotalHours >= 1 ? $"{(int)time.TotalHours} hr {time.Minutes} min" : $"{Math.Max(1, (int)Math.Round(time.TotalMinutes))} min";

    public static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        _ => $"{bytes / 1024.0:0} KB"
    };

    public static Rectangle Spacer(double width) => new() { Width = width };

    // A context menu attached to an element.
    public static MenuFlyout Menu(params (string Label, string Glyph, Action? Action)[] items)
    {
        var menu = new MenuFlyout();
        foreach (var (label, glyph, action) in items)
        {
            if (label == "-") { menu.Items.Add(new MenuFlyoutSeparator()); continue; }
            var item = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = glyph }, IsEnabled = action is not null };
            if (action is not null) item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        return menu;
    }

    public static ScrollViewer VerticalScroll(UIElement content, Thickness padding) => new()
    {
        Content = content, Padding = padding, HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
}
