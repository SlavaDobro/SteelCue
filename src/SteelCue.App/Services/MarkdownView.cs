using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using SteelCue.Core.Practice;

namespace SteelCue.App.Services;

/// <summary>
/// Показывает ответ модели с оформлением: заголовки, списки и блоки кода моноширинным шрифтом.
/// Пока ответ приходит по частям, документ перестраивается не чаще одного раза за проход диспетчера,
/// а прокрутка сохраняется.
/// </summary>
public static class MarkdownView
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.RegisterAttached(
        "Markdown",
        typeof(string),
        typeof(MarkdownView),
        new PropertyMetadata(null, OnMarkdownChanged));

    private static readonly DependencyProperty PendingProperty = DependencyProperty.RegisterAttached(
        "Pending", typeof(bool), typeof(MarkdownView), new PropertyMetadata(false));

    private static readonly FontFamily CodeFont = new("Cascadia Mono, Cascadia Code, Consolas, Courier New");

    public static string? GetMarkdown(DependencyObject element) => (string?)element.GetValue(MarkdownProperty);

    public static void SetMarkdown(DependencyObject element, string? value) => element.SetValue(MarkdownProperty, value);

    private static void OnMarkdownChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not FlowDocumentScrollViewer viewer || (bool)viewer.GetValue(PendingProperty))
        {
            return;
        }

        viewer.SetValue(PendingProperty, true);
        viewer.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            viewer.SetValue(PendingProperty, false);
            Render(viewer);
        });
    }

    private static void Render(FlowDocumentScrollViewer viewer)
    {
        var scroll = FindScroll(viewer);
        var offset = scroll?.VerticalOffset ?? 0;
        var atEnd = scroll is not null && scroll.ScrollableHeight > 0 && offset >= scroll.ScrollableHeight - 24;

        viewer.Document = Build(GetMarkdown(viewer), viewer.FontSize);

        if (scroll is not null && offset > 0)
        {
            viewer.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (atEnd)
                {
                    scroll.ScrollToEnd();
                }
                else
                {
                    scroll.ScrollToVerticalOffset(offset);
                }
            });
        }
    }

    public static FlowDocument Build(string? markdown, double fontSize)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            FontSize = fontSize,
            LineHeight = fontSize * 1.45,
            TextAlignment = TextAlignment.Left,
        };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "CueText");

        foreach (var block in MarkdownLite.Parse(markdown))
        {
            switch (block.Kind)
            {
                case MarkdownBlockKind.Heading:
                    var heading = new Paragraph { Margin = new Thickness(0, 4, 0, 6), FontWeight = FontWeights.SemiBold, FontSize = fontSize + 2 };
                    AddInline(heading, block.Text);
                    document.Blocks.Add(heading);
                    break;
                case MarkdownBlockKind.Bullet:
                    var bullet = new Paragraph { Margin = new Thickness(14, 0, 0, 4), TextIndent = -12 };
                    bullet.Inlines.Add(new Run("• "));
                    AddInline(bullet, block.Text);
                    document.Blocks.Add(bullet);
                    break;
                case MarkdownBlockKind.Code:
                    var code = new Paragraph(new Run(block.Text))
                    {
                        FontFamily = CodeFont,
                        FontSize = fontSize - 0.5,
                        LineHeight = (fontSize - 0.5) * 1.35,
                        Padding = new Thickness(10, 8, 10, 8),
                        Margin = new Thickness(0, 2, 0, 10),
                        BorderThickness = new Thickness(1),
                    };
                    code.SetResourceReference(Paragraph.BackgroundProperty, "CueSurface");
                    code.SetResourceReference(Paragraph.BorderBrushProperty, "CueCardBorder");
                    document.Blocks.Add(code);
                    break;
                default:
                    var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                    AddInline(paragraph, block.Text);
                    document.Blocks.Add(paragraph);
                    break;
            }
        }

        return document;
    }

    private static void AddInline(Paragraph paragraph, string text)
    {
        foreach (var (part, bold, isCode) in MarkdownLite.Inline(text))
        {
            var run = new Run(part);
            if (bold)
            {
                run.FontWeight = FontWeights.SemiBold;
            }

            if (isCode)
            {
                run.FontFamily = CodeFont;
                run.SetResourceReference(TextElement.ForegroundProperty, "CueAccent");
            }

            paragraph.Inlines.Add(run);
        }
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroll)
            {
                return scroll;
            }

            if (FindScroll(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
