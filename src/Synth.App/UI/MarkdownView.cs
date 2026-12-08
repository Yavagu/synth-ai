using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdTables = Markdig.Extensions.Tables;
using DocumentList = System.Windows.Documents.List;

namespace Synth.UI;

internal sealed class MarkdownTheme
{
    public required Brush Body { get; init; }
    public required Brush Muted { get; init; }
    public required Brush Accent { get; init; }
    public required Brush CodePanel { get; init; }
    public required Brush Surface { get; init; }
    public required Brush Stroke { get; init; }
    public required Brush Selection { get; init; }
    public double SelectionOpacity { get; init; }
    public double BodyFontSize { get; init; }
    public double BodyLineHeight { get; init; }
    public double CodeFontSize { get; init; }
    public double CodeLineHeight { get; init; }
    public double InlineCodeFontSize { get; init; }
    public double TableFontSize { get; init; }
    public double TableLineHeight { get; init; }
    public double[] HeadingSizes { get; init; } = [];
    public double BlockGap { get; init; }
    public double HeadingGap { get; init; }
    public double OrderedListPadding { get; init; }
    public double UnorderedListPadding { get; init; }
    public Thickness CodePadding { get; init; }
    public double CodeCornerRadius { get; init; }
    public Thickness TableCellPadding { get; init; }
    public bool IsCloud { get; init; }

    public static readonly MarkdownTheme Dark = new()
    {
        Body = Ink(0xF2, 0xEE, 0xE8),
        Muted = Ink(0xBA, 0xB5, 0xAF),
        Accent = Ink(0xF1, 0xAD, 0x79),
        CodePanel = Ink(0x17, 0x19, 0x1C),
        Surface = Ink(0x2A, 0x2D, 0x30),
        Stroke = Ink(0x39, 0x3D, 0x42),
        Selection = Ink(0xF1, 0xAD, 0x79),
        SelectionOpacity = 0.35,
        BodyFontSize = 14.5,
        BodyLineHeight = 22,
        CodeFontSize = 13,
        CodeLineHeight = 20,
        InlineCodeFontSize = 13.5,
        TableFontSize = 13.5,
        TableLineHeight = 20,
        HeadingSizes = [21, 18, 16, 15],
        BlockGap = 8,
        HeadingGap = 14,
        OrderedListPadding = 28,
        UnorderedListPadding = 20,
        CodePadding = new Thickness(12, 8, 12, 12),
        CodeCornerRadius = 10,
        TableCellPadding = new Thickness(8, 5, 8, 5),
        IsCloud = false
    };

    public static readonly MarkdownTheme Cloud = new()
    {
        Body = Dark.Body,
        Muted = Dark.Muted,
        Accent = Dark.Accent,
        CodePanel = Dark.CodePanel,
        Surface = Dark.Surface,
        Stroke = Dark.Stroke,
        Selection = Dark.Selection,
        SelectionOpacity = 0.45,
        BodyFontSize = 14.5,
        BodyLineHeight = 21,
        CodeFontSize = 12.5,
        CodeLineHeight = 18,
        InlineCodeFontSize = 13,
        TableFontSize = 12.5,
        TableLineHeight = 18,
        HeadingSizes = [17.5, 16, 15, 14.5],
        BlockGap = 6,
        HeadingGap = 10,
        OrderedListPadding = 24,
        UnorderedListPadding = 18,
        CodePadding = new Thickness(10, 6, 10, 8),
        CodeCornerRadius = 8,
        TableCellPadding = new Thickness(6, 4, 6, 4),
        IsCloud = true
    };

    private static Brush Ink(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class MarkdownReveal
{
    private readonly List<(int CumulativeNonWs, Action Apply)> _steps;
    private readonly List<Action> _trailingZero;
    private int _cursor;

    internal MarkdownReveal(FrameworkElement view, List<(int CumulativeNonWs, Action Apply)> steps,
        List<Action> trailingZero, int totalNonWs)
    {
        View = view;
        _steps = steps;
        _trailingZero = trailingZero;
        TotalNonWs = totalNonWs;
    }

    public FrameworkElement View { get; }
    public int TotalNonWs { get; }
    public int RevealedNonWs { get; private set; }
    public int RemainingSteps => _steps.Count - _cursor;
    public bool IsComplete => _cursor >= _steps.Count;

    public void RevealToNonWs(int targetNonWs)
    {
        while (_cursor < _steps.Count && _steps[_cursor].CumulativeNonWs <= targetNonWs)
        {
            _steps[_cursor].Apply();
            RevealedNonWs = _steps[_cursor].CumulativeNonWs;
            _cursor++;
        }
        if (_cursor >= _steps.Count) FlushTrailing();
    }

    public void RevealNextSteps(int count)
    {
        int end = Math.Min(_steps.Count, _cursor + Math.Max(1, count));
        while (_cursor < end)
        {
            _steps[_cursor].Apply();
            RevealedNonWs = _steps[_cursor].CumulativeNonWs;
            _cursor++;
        }
        if (_cursor >= _steps.Count) FlushTrailing();
    }

    public void RevealAll()
    {
        while (_cursor < _steps.Count)
        {
            _steps[_cursor].Apply();
            RevealedNonWs = _steps[_cursor].CumulativeNonWs;
            _cursor++;
        }
        FlushTrailing();
    }

    private void FlushTrailing()
    {
        if (_trailingZero.Count == 0) return;
        foreach (var action in _trailingZero) action();
        _trailingZero.Clear();
    }
}

/// <summary>Converts completed messages directly to selectable WPF content.</summary>
public static class MarkdownView
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseAutoLinks()
        .UsePipeTables()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .Build();

    private static readonly FontFamily BodyFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    public static FrameworkElement Render(string markdown) => Render(markdown, MarkdownTheme.Dark);

    internal static FrameworkElement Render(string markdown, MarkdownTheme theme)
    {
        // Large pasted logs can otherwise create thousands of document elements.
        if (markdown.Length > 80_000) return PlainText(markdown, theme);
        try
        {
            var document = CreateDocument(theme);
            Blocks(Markdown.Parse(markdown, Pipeline), document.Blocks, theme, null, () => { });
            return CreateViewer(document, theme);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
        {
            // A parser limit or unsupported FlowDocument structure must not hide a reply.
            return PlainText(markdown, theme);
        }
    }

    public static MarkdownReveal CreateCloudReveal(string markdown)
    {
        var theme = MarkdownTheme.Cloud;
        if (markdown.Length > 80_000) return PlainTextReveal(markdown, theme);
        try
        {
            var document = CreateDocument(theme);
            var builder = new RevealBuilder();
            Blocks(Markdown.Parse(markdown, Pipeline), document.Blocks, theme, builder, () => { });
            return new MarkdownReveal(CreateViewer(document, theme), builder.Steps, builder.PendingZero, builder.TotalNonWs);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
        {
            return PlainTextReveal(markdown, theme);
        }
    }

    private static FlowDocument CreateDocument(MarkdownTheme theme) => new()
    {
        PagePadding = new Thickness(0),
        FontFamily = BodyFont,
        FontSize = theme.BodyFontSize,
        Foreground = theme.Body,
        Background = Brushes.Transparent,
        LineHeight = theme.BodyLineHeight,
        TextAlignment = TextAlignment.Left
    };

    private static RichTextBox CreateViewer(FlowDocument document, MarkdownTheme theme)
    {
        RichTextBox viewer = theme.IsCloud
            ? new CloudDocumentView(document)
            : new RichTextBox(document) { IsDocumentEnabled = true };
        ConfigureViewer(viewer, theme);
        return viewer;
    }

    private static void ConfigureViewer(TextBoxBase viewer, MarkdownTheme theme)
    {
        viewer.Style = null;
        viewer.IsReadOnly = true;
        viewer.IsUndoEnabled = false;
        viewer.AllowDrop = false;
        viewer.BorderThickness = viewer.Padding = new Thickness(0);
        viewer.Background = Brushes.Transparent;
        viewer.Foreground = theme.Body;
        viewer.SelectionBrush = theme.Selection;
        viewer.SelectionOpacity = theme.SelectionOpacity;
        viewer.FocusVisualStyle = null;
        viewer.HorizontalScrollBarVisibility = viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        if (theme.IsCloud)
        {
            viewer.Focusable = false;
            viewer.IsTabStop = false;
            viewer.ContextMenu = null;
            viewer.ContextMenuOpening += (_, e) => e.Handled = true;
            viewer.Cursor = Cursors.Arrow;
        }
        // The chat or cloud owns scrolling even over a nested code block.
        viewer.PreviewMouseWheel += (_, e) =>
        {
            if (VisualTreeHelper.GetParent(viewer) is not UIElement parent) return;
            e.Handled = true;
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent
            });
        };
    }

    private static TextBox PlainText(string text, MarkdownTheme theme, bool isCode = false)
    {
        var box = new TextBox
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = isCode ? Mono : BodyFont,
            FontSize = isCode ? theme.CodeFontSize : theme.BodyFontSize
        };
        ConfigureViewer(box, theme);
        if (theme.IsCloud) box.IsHitTestVisible = false;
        TextBlock.SetLineHeight(box, isCode ? theme.CodeLineHeight : theme.BodyLineHeight);
        return box;
    }

    private static MarkdownReveal PlainTextReveal(string text, MarkdownTheme theme)
    {
        var box = PlainText("", theme);
        var builder = new RevealBuilder();
        foreach (var (token, nonWs) in Tokenize(text))
            builder.Add(nonWs, () => box.AppendText(token));
        return new MarkdownReveal(box, builder.Steps, builder.PendingZero, builder.TotalNonWs);
    }

    private static void Blocks(ContainerBlock source, BlockCollection target, MarkdownTheme theme,
        RevealBuilder? reveal, Action ensureParent, int depth = 0)
    {
        if (depth > 24) throw new FormatException();
        foreach (var node in source)
        {
            if (node is ThematicBreakBlock)
            {
                var rule = new BlockUIContainer(new Border { Height = 1, Background = theme.Stroke });
                void AttachRule()
                {
                    ensureParent();
                    rule.Margin = new Thickness(0, target.Count == 0 ? 0 : theme.BlockGap, 0, 0);
                    target.Add(rule);
                }
                if (reveal is null) AttachRule();
                else reveal.AddZero(AttachRule);
                continue;
            }

            switch (node)
            {
                case CodeBlock code:
                    Code(code, target, theme, reveal, ensureParent);
                    break;
                case HeadingBlock heading:
                    ParagraphFor(heading, target, theme, reveal, ensureParent);
                    break;
                case ParagraphBlock paragraph:
                    ParagraphFor(paragraph, target, theme, reveal, ensureParent);
                    break;
                case ListBlock list:
                    ListFor(list, target, theme, reveal, ensureParent, depth + 1);
                    break;
                case QuoteBlock quote:
                    Quote(quote, target, theme, reveal, ensureParent, depth + 1);
                    break;
                case MdTables.Table table:
                    TableFor(table, target, theme, reveal, ensureParent, depth + 1);
                    break;
            }
        }
    }

    private static Action AttachOnce(System.Windows.Documents.Block block, BlockCollection target,
        double gap, Action ensureParent)
    {
        bool attached = false;
        return () =>
        {
            if (attached) return;
            attached = true;
            ensureParent();
            block.Margin = new Thickness(0, target.Count == 0 ? 0 : gap, 0, 0);
            target.Add(block);
        };
    }

    private static void ParagraphFor(LeafBlock leaf, BlockCollection target, MarkdownTheme theme,
        RevealBuilder? reveal, Action ensureParent)
    {
        var paragraph = new Paragraph();
        double gap = leaf is HeadingBlock ? theme.HeadingGap : theme.BlockGap;
        if (leaf is HeadingBlock heading)
        {
            paragraph.FontWeight = FontWeights.SemiBold;
            int idx = Math.Clamp(heading.Level - 1, 0, theme.HeadingSizes.Length - 1);
            paragraph.FontSize = theme.HeadingSizes[idx];
            paragraph.LineHeight = paragraph.FontSize + 7;
        }
        var ensureBlock = AttachOnce(paragraph, target, gap, ensureParent);
        if (reveal is null)
        {
            ensureBlock();
            if (leaf.Inline is { } content) Inlines(content, paragraph.Inlines, theme, null, () => { });
        }
        else if (leaf.Inline is { } content)
        {
            Inlines(content, paragraph.Inlines, theme, reveal, ensureBlock);
        }
    }

    private static void ListFor(ListBlock source, BlockCollection target, MarkdownTheme theme,
        RevealBuilder? reveal, Action ensureParent, int depth)
    {
        int.TryParse(source.OrderedStart, out int start);
        var list = new DocumentList
        {
            MarkerStyle = source.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            StartIndex = Math.Max(1, start),
            Padding = new Thickness(source.IsOrdered ? theme.OrderedListPadding : theme.UnorderedListPadding, 0, 0, 0)
        };
        var ensureList = AttachOnce(list, target, theme.BlockGap, ensureParent);
        if (reveal is null) ensureList();

        foreach (var child in source.OfType<ListItemBlock>())
        {
            var item = new ListItem();
            bool itemAttached = false;
            void EnsureItem()
            {
                if (itemAttached) return;
                itemAttached = true;
                ensureList();
                item.Margin = new Thickness(0, list.ListItems.Count == 0 ? 0 : 3, 0, 0);
                list.ListItems.Add(item);
            }
            if (reveal is null) EnsureItem();
            Blocks(child, item.Blocks, theme, reveal, EnsureItem, depth);
        }
    }

    private static void Quote(QuoteBlock source, BlockCollection target, MarkdownTheme theme,
        RevealBuilder? reveal, Action ensureParent, int depth)
    {
        var section = new Section
        {
            BorderBrush = theme.Accent,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 2, 0, 2),
            Foreground = theme.Muted
        };
        var ensureSection = AttachOnce(section, target, theme.BlockGap, ensureParent);
        if (reveal is null) ensureSection();
        Blocks(source, section.Blocks, theme, reveal, ensureSection, depth);
    }

    private static void TableFor(MdTables.Table source, BlockCollection target, MarkdownTheme theme,
        RevealBuilder? reveal, Action ensureParent, int depth)
    {
        var table = new Table { CellSpacing = 0, FontSize = theme.TableFontSize, LineHeight = theme.TableLineHeight };
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        var ensureTable = AttachOnce(table, target, theme.BlockGap, ensureParent);
        if (reveal is null) ensureTable();

        foreach (var row in source.OfType<MdTables.TableRow>())
        {
            var display = new TableRow();
            if (row.IsHeader)
            {
                display.Background = theme.Surface;
                display.FontWeight = FontWeights.SemiBold;
            }
            bool rowAttached = false;
            void EnsureRow()
            {
                if (rowAttached) return;
                rowAttached = true;
                ensureTable();
                group.Rows.Add(display);
            }
            bool isFirstRow = reveal is null && group.Rows.Count == 0;
            if (reveal is null) EnsureRow();

            foreach (var cell in row.OfType<MdTables.TableCell>())
            {
                int index = display.Cells.Count;
                var output = new TableCell
                {
                    Padding = theme.TableCellPadding,
                    BorderBrush = theme.Stroke,
                    BorderThickness = new Thickness(index == 0 ? 1 : 0, isFirstRow ? 1 : 0, 1, 1)
                };
                if (index < source.ColumnDefinitions.Count)
                    output.TextAlignment = source.ColumnDefinitions[index].Alignment switch
                    {
                        MdTables.TableColumnAlign.Right => TextAlignment.Right,
                        MdTables.TableColumnAlign.Center => TextAlignment.Center,
                        _ => TextAlignment.Left
                    };
                display.Cells.Add(output);
                Blocks(cell, output.Blocks, theme, reveal, () =>
                {
                    bool firstAttached = group.Rows.Count == 0;
                    EnsureRow();
                    if (firstAttached)
                    {
                        for (int c = 0; c < display.Cells.Count; c++)
                            display.Cells[c].BorderThickness = new Thickness(c == 0 ? 1 : 0, 1, 1, 1);
                    }
                }, depth);
            }
        }
    }

    private static void Inlines(ContainerInline source, InlineCollection target, MarkdownTheme theme,
        RevealBuilder? reveal, Action ensureParent, int depth = 0, bool links = true)
    {
        if (depth > 32) throw new FormatException();
        foreach (var item in source)
        {
            switch (item)
            {
                case LiteralInline literal:
                    EmitText(literal.Content.ToString(), target, reveal, ensureParent, null);
                    break;
                case LineBreakInline:
                    if (reveal is null) target.Add(new LineBreak());
                    else reveal.AddZero(() => { ensureParent(); target.Add(new LineBreak()); });
                    break;
                case HtmlEntityInline entity:
                    EmitText(entity.Transcoded.ToString(), target, reveal, ensureParent, null);
                    break;
                case CodeInline code:
                    EmitText(code.Content, target, reveal, ensureParent, run =>
                    {
                        run.FontFamily = Mono;
                        run.FontSize = theme.InlineCodeFontSize;
                        run.Background = theme.CodePanel;
                        run.Foreground = theme.Accent;
                    });
                    break;
                case EmphasisInline emphasis:
                    var format = new Span();
                    if (emphasis.DelimiterChar == '~') format.TextDecorations = TextDecorations.Strikethrough;
                    else if (emphasis.DelimiterCount >= 2) format.FontWeight = FontWeights.Bold;
                    else format.FontStyle = FontStyles.Italic;
                    var ensureFormat = AttachInlineOnce(format, target, ensureParent);
                    if (reveal is null) ensureFormat();
                    Inlines(emphasis, format.Inlines, theme, reveal, ensureFormat, depth + 1, links);
                    break;
                case AutolinkInline auto:
                    var url = Link(links ? auto.Url : null, theme);
                    if (reveal is null)
                    {
                        url.Inlines.Add(new Run(auto.Url));
                        target.Add(url);
                    }
                    else
                    {
                        int nonWs = CountNonWhitespace(auto.Url);
                        reveal.Add(nonWs, () =>
                        {
                            ensureParent();
                            url.Inlines.Add(new Run(auto.Url));
                            target.Add(url);
                        });
                    }
                    break;
                case LinkInline link:
                    // Images are labels only. Never download remote content to render a message.
                    var label = Link(links && !link.IsImage ? link.Url : null, theme);
                    if (link.IsImage) label.Foreground = theme.Muted;
                    var ensureLabel = AttachInlineOnce(label, target, ensureParent);
                    if (link.FirstChild is null)
                    {
                        string fallback = link.IsImage ? "[Image]" : link.Url ?? "";
                        if (reveal is null)
                        {
                            ensureLabel();
                            label.Inlines.Add(new Run(fallback));
                        }
                        else if (link.IsImage)
                        {
                            reveal.AddZero(() =>
                            {
                                ensureLabel();
                                label.Inlines.Add(new Run(fallback));
                            });
                        }
                        else
                        {
                            reveal.Add(CountNonWhitespace(fallback), () =>
                            {
                                ensureLabel();
                                label.Inlines.Add(new Run(fallback));
                            });
                        }
                    }
                    else
                    {
                        if (reveal is null) ensureLabel();
                        Inlines(link, label.Inlines, theme, reveal, ensureLabel, depth + 1, false);
                    }
                    break;
                case ContainerInline container:
                    Inlines(container, target, theme, reveal, ensureParent, depth + 1, links);
                    break;
            }
        }
    }

    private static Action AttachInlineOnce(System.Windows.Documents.Inline inline, InlineCollection target, Action ensureParent)
    {
        bool attached = false;
        return () =>
        {
            if (attached) return;
            attached = true;
            ensureParent();
            target.Add(inline);
        };
    }

    private static void EmitText(string text, InlineCollection target, RevealBuilder? reveal,
        Action ensureParent, Action<Run>? style)
    {
        if (reveal is null)
        {
            var run = new Run(text);
            style?.Invoke(run);
            target.Add(run);
            return;
        }

        Run? active = null;
        foreach (var (token, nonWs) in Tokenize(text))
        {
            reveal.Add(nonWs, () =>
            {
                if (active is null)
                {
                    ensureParent();
                    active = new Run(token);
                    style?.Invoke(active);
                    target.Add(active);
                }
                else
                {
                    active.Text += token;
                }
            });
        }
    }

    private static Span Link(string? url, MarkdownTheme theme)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
            return new Span();

        var link = new Hyperlink { Foreground = theme.Accent, Cursor = Cursors.Hand, ToolTip = uri.AbsoluteUri };
        link.Click += (_, e) =>
        {
            e.Handled = true;
            var owner = Window.GetWindow(link);
            if (MessageBox.Show(owner, $"Open this link in your browser?\n\n{uri.AbsoluteUri}", "Bunny AI",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                MessageBox.Show(owner, "Windows couldnâ€™t open this link.", "Bunny AI",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        return link;
    }

    private static void Code(CodeBlock block, BlockCollection target, MarkdownTheme theme,
        RevealBuilder? reveal, Action ensureParent)
    {
        var language = (block as FencedCodeBlock)?.Info;
        string text = block.Lines.ToString();
        string trimmed = text.TrimEnd('\n', '\r');
        var content = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var copy = CopyButton(text, theme);
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(language) ? "Code" : language,
            FontFamily = BodyFont,
            Foreground = theme.Muted,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        content.Children.Add(header);
        var codeBox = PlainText(reveal is null ? trimmed : "", theme, isCode: true);
        content.Children.Add(codeBox);
        var container = new BlockUIContainer(new Border
        {
            Background = theme.CodePanel,
            BorderBrush = theme.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(theme.CodeCornerRadius),
            Padding = theme.CodePadding,
            Child = content
        });
        var ensureBlock = AttachOnce(container, target, theme.BlockGap, ensureParent);
        if (reveal is null)
        {
            ensureBlock();
            return;
        }
        if (trimmed.Length == 0)
        {
            reveal.AddZero(ensureBlock);
            return;
        }
        foreach (var (token, nonWs) in Tokenize(trimmed))
        {
            reveal.Add(nonWs, () =>
            {
                ensureBlock();
                codeBox.AppendText(token);
            });
        }
    }

    private static Button CopyButton(string text, MarkdownTheme theme)
    {
        var label = new TextBlock { Foreground = theme.Accent, FontFamily = BodyFont, FontSize = 12 };
        label.Inlines.Add(new Run("\uE8C8  ") { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") });
        var status = new Run("Copy code");
        label.Inlines.Add(status);
        var surface = new Border
        {
            Child = label,
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 4, 6, 4)
        };
        var button = new Button
        {
            Style = null,
            Content = surface,
            Cursor = Cursors.Hand,
            ToolTip = "Copy code",
            IsEnabled = text.Length > 0,
            Focusable = !theme.IsCloud,
            IsTabStop = !theme.IsCloud,
            Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }
        };
        button.MouseEnter += (_, _) => surface.Background = theme.Surface;
        button.MouseLeave += (_, _) => surface.Background = Brushes.Transparent;
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            button.IsEnabled = false;
            try
            {
                Clipboard.SetText(text);
                status.Text = "Copied";
            }
            catch (ExternalException)
            {
                status.Text = "Clipboard busy";
            }
            await Task.Delay(1500);
            status.Text = "Copy code";
            button.IsEnabled = true;
        };
        return button;
    }

    private static IEnumerable<(string Text, int NonWs)> Tokenize(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length)
            {
                yield return (text[start..], 0);
                yield break;
            }
            int wordStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            yield return (text[start..i], i - wordStart);
        }
    }

    private static int CountNonWhitespace(string text)
    {
        int count = 0;
        foreach (char c in text)
            if (!char.IsWhiteSpace(c)) count++;
        return count;
    }

    private sealed class RevealBuilder
    {
        public List<(int CumulativeNonWs, Action Apply)> Steps { get; } = [];
        public List<Action> PendingZero { get; } = [];
        public int TotalNonWs { get; private set; }

        public void AddZero(Action apply) => PendingZero.Add(apply);

        public void Add(int nonWs, Action apply)
        {
            if (nonWs <= 0)
            {
                PendingZero.Add(apply);
                return;
            }
            Action[]? prefix = PendingZero.Count > 0 ? [.. PendingZero] : null;
            PendingZero.Clear();
            TotalNonWs += nonWs;
            Steps.Add((TotalNonWs, () =>
            {
                if (prefix != null)
                    foreach (var p in prefix) p();
                apply();
            }));
        }
    }

    private sealed class CloudDocumentView : RichTextBox
    {
        public CloudDocumentView(FlowDocument document) : base(document)
        {
            IsDocumentEnabled = true;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (IsInteractiveSource(e.OriginalSource))
                base.OnMouseLeftButtonDown(e);
        }

        private static bool IsInteractiveSource(object? source)
        {
            var current = source as DependencyObject;
            while (current != null)
            {
                if (current is Hyperlink or ButtonBase) return true;
                current = current is Visual or Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current) ?? (current is ContentElement ce ? ContentOperations.GetParent(ce) : null);
            }
            return false;
        }
    }
}

