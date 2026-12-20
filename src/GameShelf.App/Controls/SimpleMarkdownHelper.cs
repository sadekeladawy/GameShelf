using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace GameShelf.App.Controls;

/// <summary>
/// Zero-dependency lightweight Markdown renderer for Personal Game Wiki cheat sheets.
/// Converts headings (#, ##, ###), bullets (- / *), **bold**, *italic*, and `inline code / keybind`
/// directly into clean WPF TextBlocks &amp; Inlines (no WebView2, no external NuGet).
/// </summary>
public static class SimpleMarkdownHelper
{
    public static readonly DependencyProperty MarkdownTextProperty =
        DependencyProperty.RegisterAttached(
            "MarkdownText",
            typeof(string),
            typeof(SimpleMarkdownHelper),
            new PropertyMetadata(string.Empty, OnMarkdownTextChanged));

    public static string GetMarkdownText(DependencyObject obj) => (string)obj.GetValue(MarkdownTextProperty);
    public static void SetMarkdownText(DependencyObject obj, string value) => obj.SetValue(MarkdownTextProperty, value);

    private static void OnMarkdownTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel panel) return;
        RenderIntoPanel(panel, e.NewValue as string ?? string.Empty);
    }

    public static void RenderIntoPanel(Panel panel, string markdown)
    {
        panel.Children.Clear();

        if (string.IsNullOrWhiteSpace(markdown))
        {
            var empty = new TextBlock
            {
                Text = "No cheat sheet notes yet. Click Edit to jot down combos, builds, boss tips, or keybinds.",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.65
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            panel.Children.Add(empty);
            return;
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                panel.Children.Add(new Border { Height = 6 });
                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                panel.Children.Add(CreateHeading(line[4..].Trim(), fontSize: 13, topMargin: 6, isAccent: false));
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                panel.Children.Add(CreateHeading(line[3..].Trim(), fontSize: 14, topMargin: 8, isAccent: false));
                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                panel.Children.Add(CreateHeading(line[2..].Trim(), fontSize: 15.5, topMargin: 8, isAccent: true));
                continue;
            }

            if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal) ||
                line.TrimStart().StartsWith("* ", StringComparison.Ordinal))
            {
                var bulletContent = line.TrimStart()[2..].Trim();
                var grid = new Grid { Margin = new Thickness(4, 2, 0, 2) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var dot = new TextBlock
                {
                    Text = "•",
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Top
                };
                dot.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

                var tb = CreateInlineTextBlock(bulletContent, fontSize: 12.5);
                Grid.SetColumn(tb, 1);

                grid.Children.Add(dot);
                grid.Children.Add(tb);
                panel.Children.Add(grid);
                continue;
            }

            var paragraph = CreateInlineTextBlock(line, fontSize: 12.5);
            paragraph.Margin = new Thickness(0, 2, 0, 2);
            panel.Children.Add(paragraph);
        }
    }

    private static TextBlock CreateHeading(string text, double fontSize, double topMargin, bool isAccent)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, topMargin, 0, 3)
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, isAccent ? "AccentBrush" : "TextPrimaryBrush");
        AppendFormattedInlines(tb.Inlines, text);
        return tb;
    }

    private static TextBlock CreateInlineTextBlock(string text, double fontSize)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        AppendFormattedInlines(tb.Inlines, text);
        return tb;
    }

    public static IReadOnlyList<(string Kind, string Text)> ParseInlineTokens(string text)
    {
        var tokens = new List<(string Kind, string Text)>();
        if (string.IsNullOrEmpty(text)) return tokens;

        int i = 0;
        var plain = new System.Text.StringBuilder();

        void FlushPlain()
        {
            if (plain.Length > 0)
            {
                tokens.Add(("plain", plain.ToString()));
                plain.Clear();
            }
        }

        while (i < text.Length)
        {
            // Inline code / keybind `...`
            if (text[i] == '`')
            {
                int close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    tokens.Add(("code", text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            // Bold **...**
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                int close = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain();
                    tokens.Add(("bold", text[(i + 2)..close]));
                    i = close + 2;
                    continue;
                }
            }

            // Italic *...*
            if (text[i] == '*')
            {
                int close = text.IndexOf('*', i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    tokens.Add(("italic", text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            plain.Append(text[i]);
            i++;
        }

        FlushPlain();
        return tokens;
    }

    private static void AppendFormattedInlines(InlineCollection inlines, string text)
    {
        foreach (var (kind, value) in ParseInlineTokens(text))
        {
            switch (kind)
            {
                case "bold":
                {
                    var run = new Run(value) { FontWeight = FontWeights.SemiBold };
                    run.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
                    inlines.Add(run);
                    break;
                }
                case "italic":
                {
                    inlines.Add(new Run(value) { FontStyle = FontStyles.Italic });
                    break;
                }
                case "code":
                {
                    var pill = new Border
                    {
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(5, 1, 5, 1),
                        Margin = new Thickness(1, 0, 1, -2),
                        BorderThickness = new Thickness(1),
                        Child = new TextBlock
                        {
                            Text = value,
                            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                            FontSize = 11.5,
                            FontWeight = FontWeights.SemiBold
                        }
                    };
                    pill.SetResourceReference(Border.BackgroundProperty, "GlassSurfaceStrongBrush");
                    pill.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
                    ((TextBlock)pill.Child).SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                    inlines.Add(new InlineUIContainer(pill) { BaselineAlignment = BaselineAlignment.Center });
                    break;
                }
                default:
                    inlines.Add(new Run(value));
                    break;
            }
        }
    }
}
