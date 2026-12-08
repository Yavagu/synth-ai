using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Synth.Services;

namespace Synth.UI;

public partial class MainWindow
{
    private string _chatId = Guid.NewGuid().ToString("N");
    private readonly List<Turn> _context = [];
    private bool _follow = true;
    private long _firstId = long.MaxValue;
    private int _historyVersion;

    private void NewChat(bool keepDraft = false)
    {
        CloseCompactHistory();
        if (!keepDraft)
        {
            StopSpeech();
            _pet.Dismiss();
            Draft.Clear();
            SetAttachment(null);
            Draft.Focus();
        }
        HideNotice();
        _chatId = Guid.NewGuid().ToString("N");
        _firstId = long.MaxValue;
        _context.Clear();
        Messages.Children.Clear();
        ChatScroll.Visibility = Older.Visibility = JumpLatest.Visibility = Visibility.Collapsed;
        Welcome.Visibility = Visibility.Visible;
        _follow = true;
        HighlightActive();
    }

    private async Task ShowAppChatAsync(string id, bool loadHistory)
    {
        if (_chatId == id) return;
        // The hotkey job is already active, so LoadChatAsync's navigation guard
        // cannot be used here. Load first so a failure leaves the current view intact.
        Synth.Services.Page? page = loadHistory ? await _history.LoadAsync(id) : null;
        NewChat(keepDraft: true);
        _chatId = id;
        HighlightActive();
        if (page == null) return;
        _context.AddRange(page.Items.TakeLast(8).Select(item => item.Turn));
        Older.Visibility = ShowIf(page.HasOlder);
        _firstId = page.Items.FirstOrDefault()?.Id ?? long.MaxValue;
        foreach (var item in page.Items)
        {
            var block = AddQuestion(item.Turn.Question, item.Image, item.Turn.Model);
            Complete(block, item.Turn);
        }
        ChatScroll.ScrollToEnd();
    }

    private void OnNew(object sender, RoutedEventArgs e)
    {
        if (CanNavigate) NewChat();
    }

    private Button SmallIcon(string glyph, string label)
    {
        var b = new Button
        {
            Style = Look("Icon"), Width = 28, Height = 28, FontSize = 13, ToolTip = label, Content = glyph
        };
        System.Windows.Automation.AutomationProperties.SetName(b, label);
        return b;
    }

    private async Task RefreshHistoryAsync(bool more = false)
    {
        int version = ++_historyVersion;
        var list = await _history.ListAsync(more ? HistoryRows.Children.Count : 0);
        if (_quitting || version != _historyVersion) return;
        if (!more) HistoryRows.Children.Clear();
        foreach (var item in list)
        {
            var row = new Grid { Tag = item.Id, Margin = new Thickness(2, 1, 5, 1) };
            var go = new Button
            {
                Style = Look("Ghost"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new TextBlock { Text = item.Title, TextTrimming = TextTrimming.CharacterEllipsis },
                Padding = new Thickness(10, 8, 26, 8), ToolTip = item.Title
            };
            go.Click += async (_, _) => await LoadChatAsync(item.Id);
            var remove = SmallIcon("\uE74D", "Delete chat");
            remove.HorizontalAlignment = HorizontalAlignment.Right;
            remove.Opacity = 0;
            remove.Click += async (_, _) => await DeleteAsync(item.Id);
            row.MouseEnter += (_, _) => remove.Opacity = 1;
            row.MouseLeave += (_, _) => remove.Opacity = 0;
            remove.IsKeyboardFocusedChanged += (_, _) => remove.Opacity = remove.IsKeyboardFocused || row.IsMouseOver ? 1 : 0;
            row.Children.Add(go);
            row.Children.Add(remove);
            HistoryRows.Children.Add(row);
        }
        HighlightActive();
        MoreHistory.Visibility = ShowIf(list.Count == 50);
        EmptyHistory.Visibility = ShowIf(HistoryRows.Children.Count == 0);
        ClearButton.Visibility = ShowIf(HistoryRows.Children.Count != 0);
    }

    private void HighlightActive()
    {
        foreach (Grid row in HistoryRows.Children)
        {
            var button = (Button)row.Children[0];
            var active = (string)row.Tag == _chatId;
            button.Background = active ? Paint("Panel") : Brushes.Transparent;
            button.Foreground = Paint(active ? "Accent" : "Ink");
        }
    }

    private async void OnMoreHistory(object sender, RoutedEventArgs e)
    {
        try { await RefreshHistoryAsync(true); }
        catch { Notify("Couldn't read more conversations.", true); }
    }

    private async void OnClear(object sender, RoutedEventArgs e) => await DeleteAsync(null);

    private async Task DeleteAsync(string? id)
    {
        if (!CanNavigate) return;
        _navigating = true;
        UpdateControls();
        try
        {
            string message = id == null ? "Delete all saved chats and images from this PC?" : "Delete this chat and its saved images?";
            if (MessageBox.Show(this, message, "Synth", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await _history.DeleteAsync(id);
            if (id == null || id == _chatId) NewChat();
            await RefreshHistoryAsync();
        }
        catch { Notify("Couldn't delete saved history.", true); }
        finally { _navigating = false; UpdateControls(); }
    }

    private async void OnOlder(object sender, RoutedEventArgs e) => await LoadChatAsync(_chatId, true);

    private async Task LoadChatAsync(string id, bool older = false)
    {
        if (!CanNavigate || !older && _chatId == id) return;
        _navigating = true;
        UpdateControls();
        try
        {
            var page = await _history.LoadAsync(id, older ? _firstId : long.MaxValue);
            if (!older)
            {
                NewChat();
                _chatId = id;
                HighlightActive();
                _context.AddRange(page.Items.TakeLast(8).Select(t => t.Turn));
            }
            var offset = ChatScroll.VerticalOffset;
            var height = ChatScroll.ExtentHeight;
            _follow = !older;
            Older.Visibility = ShowIf(page.HasOlder);
            _firstId = page.Items.FirstOrDefault()?.Id ?? long.MaxValue;
            int index = 0;
            foreach (var item in page.Items)
            {
                var block = AddQuestion(item.Turn.Question, item.Image, item.Turn.Model, index++);
                Complete(block, item.Turn);
            }
            if (older)
            {
                ChatScroll.UpdateLayout();
                ChatScroll.ScrollToVerticalOffset(offset + ChatScroll.ExtentHeight - height);
            }
            else ChatScroll.ScrollToEnd();
        }
        catch { Notify("Couldn't open this conversation under the current Windows account.", true); }
        finally { _navigating = false; UpdateControls(); }
    }

    private void OnChatScroll(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != ChatScroll) return;
        if (e.ExtentHeightChange == 0 && e.VerticalChange != 0)
            _follow = ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset < 28;
        if (_follow && e.ExtentHeightChange != 0) ChatScroll.ScrollToEnd();
        JumpLatest.Visibility = ShowIf(ChatScroll.Visibility == Visibility.Visible && !_follow &&
            ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset >= 28);
    }

    private void OnJumpLatest(object sender, RoutedEventArgs e)
    {
        _follow = true;
        ChatScroll.ScrollToEnd();
        JumpLatest.Visibility = Visibility.Collapsed;
        if (ReferenceEquals(sender, JumpLatest)) Draft.Focus();
    }

    private static BitmapImage Thumbnail(byte[] data, int width)
    {
        using var stream = new MemoryStream(data);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (width > 0)
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if (Math.Max(frame.PixelWidth, frame.PixelHeight) > width)
            {
                if (frame.PixelWidth >= frame.PixelHeight) bitmap.DecodePixelWidth = width;
                else bitmap.DecodePixelHeight = width;
            }
            stream.Position = 0;
        }
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void Preview(byte[] image)
    {
        var panel = new Image { Source = Thumbnail(image, 0), Stretch = Stretch.Uniform };
        var window = new ShellWindow
        {
            Owner = this, Title = "Image · Synth", Background = Paint("Surface"),
            Width = Math.Min(950, SystemParameters.WorkArea.Width * .85),
            Height = Math.Min(660, SystemParameters.WorkArea.Height * .85),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel
        };
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        window.ShowDialog();
    }

    private sealed record ChatBlock(StackPanel Body, TextBlock Pending, StackPanel Actions, Brush Alert, string Question, byte[]? Image)
    {
        internal void Stream(string content) => Pending.Text = content;
        internal void Interrupt(string message)
        {
            if (Pending.Text == "Waiting for a reply…") Pending.Text = "";
            Body.Children.Add(new TextBlock { Text = message, Foreground = Alert, TextWrapping = TextWrapping.Wrap });
            Actions.Visibility = Visibility.Visible;
        }
    }

    private ChatBlock AddQuestion(string question, byte[]? jpeg, string model, int? index = null)
    {
        ChatScroll.Visibility = Visibility.Visible;
        Welcome.Visibility = Visibility.Collapsed;
        var row = new StackPanel { Margin = new Thickness(0, 12, 0, 22) };
        var user = new StackPanel { Margin = new Thickness(0, 0, 0, 20) };
        user.Children.Add(new TextBlock
        {
            Text = "You", Foreground = Paint("Subtle"), FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 5)
        });
        if (!string.IsNullOrWhiteSpace(question))
            user.Children.Add(new TextBlock { Text = question, FontSize = 15, TextWrapping = TextWrapping.Wrap, LineHeight = 22 });
        if (jpeg != null)
        {
            var preview = new Image
            {
                Source = Thumbnail(jpeg, 560), MaxWidth = 246, MaxHeight = 136,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            RenderOptions.SetBitmapScalingMode(preview, BitmapScalingMode.HighQuality);
            var open = new Button
            {
                Style = Look("Ghost"), Content = preview, Padding = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 7, 0, 0),
                ToolTip = "Open attached image"
            };
            System.Windows.Automation.AutomationProperties.SetName(open, "Open attached image");
            open.Click += (_, _) => Preview(jpeg);
            user.Children.Add(open);
        }
        row.Children.Add(user);

        var byline = new DockPanel();
        byline.Margin = new Thickness(0, 0, 0, 5);
        byline.Children.Add(new TextBlock
        {
            Text = "Synth", Foreground = Paint("Accent"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0), FontWeight = FontWeights.SemiBold
        });
        byline.Children.Add(new TextBlock
        {
            Text = model, VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Foreground = Paint("Quiet"),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 330
        });
        row.Children.Add(byline);
        var pending = new TextBlock { Text = "Waiting for a reply…", TextWrapping = TextWrapping.Wrap, FontSize = 14.5, LineHeight = 22 };
        var body = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        body.Children.Add(pending);
        row.Children.Add(body);
        var actions = new StackPanel
        {
            Visibility = Visibility.Collapsed, Orientation = Orientation.Horizontal
        };
        var reuse = SmallIcon("\uE70F", "Edit and resend");
        reuse.Click += (_, _) =>
        {
            if (!CanNavigate) return;
            StopSpeech();
            Draft.Text = question;
            Draft.CaretIndex = Draft.Text.Length;
            SetAttachment(jpeg);
            Draft.Focus();
        };
        actions.Children.Add(reuse);
        row.Children.Add(actions);
        if (index != null) Messages.Children.Insert(index.Value, row);
        else
        {
            _follow = true;
            Messages.Children.Add(row);
            ChatScroll.ScrollToEnd();
            if (SystemParameters.ClientAreaAnimation)
                row.BeginAnimation(OpacityProperty, new DoubleAnimation(.25, 1, TimeSpan.FromMilliseconds(180)));
        }
        return new ChatBlock(body, pending, actions, Paint("Danger"), question, jpeg);
    }

    private void Complete(ChatBlock block, Turn turn)
    {
        var formatted = MarkdownView.Render(turn.Answer);
        block.Body.Children.Clear();
        block.Body.Children.Add(formatted);
        var copy = SmallIcon("\uE8C8", "Copy answer");
        copy.Click += async (_, _) => await CopyAsync(turn.Answer, true);
        var replay = SmallIcon("\uE767", "Read aloud");
        replay.Click += (_, _) => { if (CanNavigate) Read(turn.Answer, false); };
        block.Actions.Children.Insert(0, copy);
        block.Actions.Children.Insert(1, replay);
        block.Actions.Children.Add(new TextBlock
        {
            Text = turn.Time.ToLocalTime().ToString("t"), Foreground = Paint("Quiet"),
            Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 11
        });
        block.Actions.Visibility = Visibility.Visible;
    }
}

