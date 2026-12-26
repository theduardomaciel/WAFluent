using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WhatsAppNative.Helpers;
using WhatsAppNative.Models;

namespace WhatsAppNative;

/// <summary>
/// The right-hand panel: Contact / Group info (click the name or photo in the header, or who
/// wrote a group's message) and New contact (its Add button, or "Add to contacts" in the chat
/// list menu).
/// </summary>
public sealed partial class MainWindow
{
    private Chat? _infoChat;
    private Chat? _infoPerson;   // Contact info showing someone out of a group, not the open chat
    private bool _newContactFromInfo;

    private void Header_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (ViewModel.SelectedChat is { IsChannel: true }) return;   // a channel has no contact card
        if (InfoPanel.Visibility == Visibility.Visible && ContactInfoView.Visibility == Visibility.Visible) CloseInfo();
        else OpenInfo();
    }

    private void OpenInfo()
    {
        if (ViewModel.SelectedChat is not { } chat) return;
        _infoPerson = null;
        ViewModel.ShowPerson(null);
        Track(chat);
        ContactInfoView.Visibility = Visibility.Visible;
        NewContactView.Visibility = Visibility.Collapsed;
        GalleryView.Visibility = Visibility.Collapsed;
        DisappearingView.Visibility = Visibility.Collapsed;
        ChatStarredView.Visibility = Visibility.Collapsed;
        InfoCloseIcon.Glyph = "\uE711";
        SearchView.Visibility = Visibility.Collapsed;
        MessageInfoView.Visibility = Visibility.Collapsed;
        InfoTitle.Text = chat.IsGroup ? Helpers.Loc.T("text.groupInfo") : Helpers.Loc.T("text.contactInfo");
        RebuildInfo();
        if (_galleryData?.Chat != chat) ViewModel.LoadChatMedia(chat);   // the count and the strip
        InfoPanel.Visibility = Visibility.Visible;
        PlaceInfoPanel();
        ScrollInfoToTop();
    }

    /// <summary>Opens at the photo, not wherever the last chat's panel was scrolled to.</summary>
    private async void ScrollInfoToTop()
    {
        ContactInfoView.ChangeView(null, 0, null, disableAnimation: true);
        await Task.Delay(120);   // after the rows and the photo have been laid out
        ContactInfoView.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>
    /// Beside the conversation when there's room; floating over its right side (with a shadow)
    /// when the conversation would be squeezed below a readable width.
    /// </summary>
    private void PlaceInfoPanel()
    {
        if (InfoPanel.Visibility != Visibility.Visible) return;
        var conversation = ContentGrid.ActualWidth - ChatListColumn.Width.Value;
        var overlay = conversation - InfoPanel.Width < 460;
        if (overlay == (Grid.GetColumn(InfoPanel) == 1)) return;
        Grid.SetColumn(InfoPanel, overlay ? 1 : 2);
        InfoPanel.HorizontalAlignment = overlay ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        InfoPanel.Shadow = overlay ? new ThemeShadow() : null;
        InfoPanel.Translation = overlay ? new System.Numerics.Vector3(0, 0, 32) : System.Numerics.Vector3.Zero;
        // Beside the chat the window's backdrop shows through, like every other surface. Floating over the
        // chat it can't: a fill there would be the messages and the doodles, so it carries Mica of its own
        // over the panes' solid colour, which is what is left where Windows paints no Mica.
        InfoBackdrop.Visibility = overlay ? Visibility.Visible : Visibility.Collapsed;
        InfoPanel.Background = Helpers.Themed.Brush(overlay ? "ChatPaneBackgroundBrush" : "WindowBodyBrush");
    }

    private void CloseInfo()
    {
        InfoPanel.Visibility = Visibility.Collapsed;
        _infoPerson = null;
        ViewModel.ShowPerson(null);
        Track(null);
    }

    // ───────────── Someone out of a group ─────────────

    /// <summary>
    /// The circle or the name beside a group message: Contact info for whoever wrote it.
    /// </summary>
    private void Sender_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (ViewModel.IsSelecting || (sender as FrameworkElement)?.Tag is not Message m || m.Sender.Length == 0) return;
        e.Handled = true;
        OpenMemberInfo(m);
    }

    /// <summary>
    /// Contact info for someone picked out of a group: their picture, the name (or the number
    /// they go by, marked "~name"), their number, and the ways to reach them. Their own chat,
    /// when this PC has one, is what those open.
    /// </summary>
    private void OpenMemberInfo(Message message)
    {
        if (ViewModel.SelectedChat is null) return;   // no chat, no one to have picked
        var theirs = ViewModel.ChatById(message.Sender)
                     ?? (message.SenderPhone.Length > 0 ? ViewModel.FindChatByPhone(message.SenderPhone) : null);
        _infoPerson = new Chat
        {
            Id = theirs?.Id ?? message.Sender,
            Name = message.SenderName,
            AvatarPath = message.SenderAvatar ?? theirs?.AvatarPath,
            PhoneCode = theirs?.PhoneCode ?? "",
            PhoneNational = theirs is { PhoneNational.Length: > 0 } known ? known.PhoneNational : message.SenderPhone,
            IsSaved = theirs?.IsSaved ?? false,
        };
        ViewModel.ShowPerson(_infoPerson);
        Track(null);
        ContactInfoView.Visibility = Visibility.Visible;
        NewContactView.Visibility = Visibility.Collapsed;
        GalleryView.Visibility = Visibility.Collapsed;
        DisappearingView.Visibility = Visibility.Collapsed;
        ChatStarredView.Visibility = Visibility.Collapsed;
        SearchView.Visibility = Visibility.Collapsed;
        MessageInfoView.Visibility = Visibility.Collapsed;
        InfoCloseIcon.Glyph = "\uE711";
        InfoTitle.Text = Helpers.Loc.T("text.contactInfo");
        RebuildInfo();
        InfoPanel.Visibility = Visibility.Visible;
        PlaceInfoPanel();
        ScrollInfoToTop();
    }

    private void InfoClose_Click(object sender, RoutedEventArgs e)
    {
        // Leaving New contact or Media, links and docs goes back to Contact info when that's where it came from.
        if (NewContactView.Visibility == Visibility.Visible && _newContactFromInfo) OpenInfo();
        else if (GalleryView.Visibility == Visibility.Visible || DisappearingView.Visibility == Visibility.Visible
                 || ChatStarredView.Visibility == Visibility.Visible) OpenInfo();
        else CloseInfo();
    }

    /// <summary>Follows the open chat: its state changes redraw the rows; another chat redraws everything.</summary>
    private void Track(Chat? chat)
    {
        if (_infoChat is not null) _infoChat.PropertyChanged -= InfoChat_PropertyChanged;
        _infoChat = chat;
        if (chat is not null) chat.PropertyChanged += InfoChat_PropertyChanged;
    }

    private void InfoChat_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Chat.Ephemeral) && DisappearingView.Visibility == Visibility.Visible) ShowDisappearingChoice();
        if ((e.PropertyName is nameof(Chat.IsMuted) or nameof(Chat.IsFavourite) or nameof(Chat.IsBlocked) or nameof(Chat.IsSaved) or nameof(Chat.Name) or nameof(Chat.Ephemeral)
                or nameof(Chat.GroupInfo))
            && ContactInfoView.Visibility == Visibility.Visible)
            RebuildInfo();
    }

    private void SetupInfoPanel()
    {
        ContentGrid.SizeChanged += (_, _) => PlaceInfoPanel();
        ChatListColumn.RegisterPropertyChangedCallback(ColumnDefinition.WidthProperty, (_, _) => PlaceInfoPanel());
        // `--panel info` / `--panel contact` opens the panel at start (screenshots, trying it out).
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "--panel");
        if (i >= 0 && i + 1 < args.Length)
        {
            var which = args[i + 1];
            Root.Loaded += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (which == "contact" && ViewModel.SelectedChat is { } chat) OpenNewContact(chat);
                else OpenInfo();
            });
        }

        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ViewModel.SelectedChat) || InfoPanel.Visibility != Visibility.Visible) return;
            if (ViewModel.SelectedChat is null) CloseInfo();
            else OpenInfo();
        };
    }

    // ───────────── Contact info ─────────────

    private void RebuildInfo()
    {
        if (ViewModel.SelectedChat is not { } chat) return;
        if (_infoPerson is { } member)
        {
            RebuildPersonInfo(member);
            return;
        }
        var person = !chat.IsGroup;

        InfoActions.Children.Clear();
        InfoActions.Children.Add(ActionButton(Glyphs.Phone2, Helpers.Loc.T("text.voice"), () => StartCall(video: false)));
        InfoActions.Children.Add(ActionButton(Glyphs.VideoCall, Helpers.Loc.T("text.video"), () => StartCall(video: true)));
        if (person && !chat.IsSaved)
            InfoActions.Children.Add(ActionButton(Glyphs.AddContact, Helpers.Loc.T("text.add"), () => OpenNewContact(chat)));
        else if (person && !ViewModel.IsSelf(chat))
            InfoActions.Children.Add(ActionButton("\uE70F", Helpers.Loc.T("text.edit"), () => OpenNewContact(chat, edit: true)));
        else if (!person)
            InfoActions.Children.Add(ActionButton(Glyphs.AddContact, Helpers.Loc.T("text.add"), OpenAddMembers));
        InfoActions.Children.Add(ActionButton("\uE721", Helpers.Loc.T("text.search"), OpenSearch));
        ShowGroupNameView();

        InfoRows.Children.Clear();
        if (!person) InfoRows.Children.Add(GroupDescriptionRow(chat));
        InfoRows.Children.Add(Divider());
        var gallery = _galleryData?.Chat == chat ? _galleryData : null;
        InfoRows.Children.Add(Row(Glyphs.Media, Helpers.Loc.T("text.mediaLinksAndDocs"), trailing: gallery?.Count.ToString() ?? ViewModel.MediaCount(chat).ToString(),
                                  action: OpenGallery));
        if (gallery is { Media.Count: > 0 }) InfoRows.Children.Add(GalleryStrip(gallery));
        InfoRows.Children.Add(Divider());
        InfoRows.Children.Add(Row(Glyphs.Star, Helpers.Loc.T("rail.starred"), action: OpenChatStarred));
        if (!chat.IsBlocked)
            InfoRows.Children.Add(Row("\uE916", Helpers.Loc.T("text.disappearingMessages"), detail: chat.EphemeralText, action: OpenDisappearing));
        InfoRows.Children.Add(Row(chat.IsMuted ? Glyphs.RingerSilent : Glyphs.Ringer, Helpers.Loc.T("text.notificationSettings"),
                                  detail: chat.IsMuted ? Helpers.Loc.T("text.muted") : null, flyout: NotificationMenu(chat)));
        InfoRows.Children.Add(Row(Glyphs.Lock, Helpers.Loc.T("text.encryption"), detail: Helpers.Loc.T("text.messagesAreEndToEnd")));
        InfoRows.Children.Add(Divider());
        InfoRows.Children.Add(chat.IsFavourite
            ? Row(Glyphs.HeartFill, Helpers.Loc.T("text.removeFromFavourites"), action: () => ViewModel.ToggleFavourite(chat))
            : Row(Glyphs.Heart, Helpers.Loc.T("text.addToFavourites"), action: () => ViewModel.ToggleFavourite(chat)));
        InfoRows.Children.Add(Row(Glyphs.Export, Helpers.Loc.T("text.exportChat"), action: () => _ = ExportChatAsync(chat)));
        InfoRows.Children.Add(Row(null, Helpers.Loc.T("text.clearChat"), danger: true, icon: Icons.MinusCircle(), action: () => _ = ConfirmAsync(Helpers.Loc.T("text.clearThisChat"),
            Helpers.Loc.T("text.allMessagesInThisChatWillBeRemoved"), Helpers.Loc.T("text.clearChat"), () => ViewModel.ChatAction(chat, "clear"))));
        if (person)
        {
            InfoRows.Children.Add(chat.IsBlocked
                ? Row(Glyphs.Block, Helpers.Loc.T("text.unblockName", chat.Name), danger: true, action: () => ViewModel.ChatAction(chat, "unblock"))
                : Row(Glyphs.Block, Helpers.Loc.T("text.blockName", chat.Name), danger: true, action: () => _ = ConfirmAsync(Helpers.Loc.T("text.blockName", chat.Name),
                    Helpers.Loc.T("text.blockedContactsCantCallYou"), Helpers.Loc.T("text.block"), () => ViewModel.ChatAction(chat, "block"))));
            InfoRows.Children.Add(Row(Glyphs.Report, Helpers.Loc.T("text.reportName", chat.Name), danger: true, action: () => _ = ConfirmAsync(Helpers.Loc.T("text.reportNameQuestion", chat.Name),
                Helpers.Loc.T("text.theirMostRecentMessageIsSent"), Helpers.Loc.T("text.report"), () => ViewModel.ReportContact(chat))));
        }
        InfoRows.Children.Add(Row(Glyphs.Delete, Helpers.Loc.T("text.deleteChat"), danger: true, action: () => _ = ConfirmAsync(Helpers.Loc.T("text.deleteChatWith", chat.Name),
            Helpers.Loc.T("text.theChatAndItsMessagesWillBeRemoved"), Helpers.Loc.T("text.deleteChat"), () => ViewModel.ChatAction(chat, "delete"))));
    }

    /// <summary>
    /// Contact info for someone out of a group: only the ways to reach them. Their own chat (when
    /// this PC has one) takes the message, the calls and the number; otherwise the number comes
    /// off the bubble, and messaging them starts that chat.
    /// </summary>
    private void RebuildPersonInfo(Chat person)
    {
        InfoActions.Children.Clear();
        if (ViewModel.ChatById(person.Id) is { } theirs)
        {
            InfoActions.Children.Add(ActionButton(Glyphs.Message, Helpers.Loc.T("text.message"), () => ViewModel.OpenChat(theirs.Id)));
            InfoActions.Children.Add(ActionButton(Glyphs.Phone2, Helpers.Loc.T("text.voice"), () => StartCallWith(person, video: false)));
            InfoActions.Children.Add(ActionButton(Glyphs.VideoCall, Helpers.Loc.T("text.video"), () => StartCallWith(person, video: true)));
        }
        else if (person.PhoneNational.Length > 0)
        {
            // No chat here yet: their number starts one.
            InfoActions.Children.Add(ActionButton(Glyphs.Message, Helpers.Loc.T("text.message"), () => ViewModel.OpenNumber(person.PhoneNational)));
        }
        ShowGroupNameView();
        InfoRows.Children.Clear();
    }

    private MenuFlyout NotificationMenu(Chat chat)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(MuteMenu(chat));
        return menu;
    }

    /// <summary>Round-cornered square with an icon, the label underneath (Voice / Video / Add).</summary>
    /// <summary>How far down the icon font's glyphs need to go to look centred (they're drawn a little high in their box).</summary>
    private const double IconNudge = 0;

    private static StackPanel ActionButton(string glyph, string label, Action action)
    {
        var button = new Button
        {
            Width = 66,
            Height = 50,
            CornerRadius = new CornerRadius(25),
            // No padding: the button's default has one more pixel under the icon than over it,
            // which left every icon sitting high in its pill.
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = glyph, FontSize = 18, Margin = new Thickness(0, IconNudge, 0, 0) },
            BorderThickness = new Thickness(0),
            Background = Helpers.Themed.Brush("SubtleFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(button);
        panel.Children.Add(new TextBlock { Text = label, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center });
        return panel;
    }

    /// <summary>One line of the panel: icon, text (+ grey detail), optional number on the right. Red for the destructive ones.</summary>
    private static Button Row(string? glyph, string text, string? detail = null, string? trailing = null, bool danger = false,
                              Action? action = null, IconElement? icon = null, FlyoutBase? flyout = null)
    {
        var color = danger ? Helpers.Themed.Brush("DangerBrush") : null;
        var grid = new Grid { ColumnSpacing = 22 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var mark = icon ?? new FontIcon { Glyph = glyph ?? "", FontSize = 18 };
        mark.VerticalAlignment = VerticalAlignment.Center;
        if (color is not null) mark.Foreground = color;
        else mark.Foreground = Helpers.Themed.Brush("TextFillColorSecondaryBrush");
        grid.Children.Add(mark);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var title = new TextBlock { Text = text, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis };
        if (color is not null) title.Foreground = color;
        texts.Children.Add(title);
        if (detail is not null)
            texts.Children.Add(new TextBlock
            {
                Text = detail, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                Foreground = Helpers.Themed.Brush("TextFillColorSecondaryBrush"),
            });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        if (trailing is not null)
        {
            var right = new TextBlock
            {
                Text = trailing, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Helpers.Themed.Brush("TextFillColorSecondaryBrush"),
            };
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
        }

        var button = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 14, 12, 14),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            IsEnabled = action is not null || flyout is not null || trailing is not null || detail is not null,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        if (flyout is not null) button.Flyout = flyout;
        else if (action is not null) button.Click += (_, _) => action();
        return button;
    }

    private static Microsoft.UI.Xaml.Shapes.Rectangle Divider() => new()
    {
        Height = 1,
        Margin = new Thickness(0, 8, 0, 8),
        Fill = Helpers.Themed.Brush("DividerStrokeColorDefaultBrush"),
    };

    private async Task ExportChatAsync(Chat chat)
    {
        var picker = new FileSavePicker { SuggestedFileName = Helpers.Loc.T("text.whatsAppChatWith", chat.Name), SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeChoices.Add(Helpers.Loc.T("text.text"), [".txt"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (await picker.PickSaveFileAsync() is { } file) ViewModel.ExportChat(chat, file.Path);
    }

    // ───────────── New contact ─────────────

    /// <summary>
    /// Opens the New contact form for a 1:1 chat, first name filled with the name they chose;
    /// or, for a saved contact (<paramref name="edit"/>), Edit contact with the saved name.
    /// </summary>
    private void OpenNewContact(Chat chat, bool edit = false)
    {
        _newContactFromInfo = InfoPanel.Visibility == Visibility.Visible && ContactInfoView.Visibility == Visibility.Visible;
        if (ViewModel.SelectedChat != chat)
        {
            ViewModel.SelectedChat = chat;
            ChatList.SelectedItem = chat;
        }
        Track(chat);
        // A saved name: its first word as the first name, the rest as the last.
        var saved = chat.Name.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        FirstNameBox.Text = edit && saved.Length > 0 ? saved[0] : chat.PushName;
        LastNameBox.Text = edit && saved.Length > 1 ? saved[1] : "";
        CountryBox.ItemsSource = new[] { chat.PhoneRegion.Length > 0 ? $"{chat.PhoneRegion} {chat.PhoneCode}" : chat.PhoneCode };
        CountryBox.SelectedIndex = 0;
        PhoneBox.Text = chat.PhoneNational.Length > 0 ? chat.PhoneNational : chat.Name;
        SyncToPhoneSwitch.IsOn = false;
        SaveContactButton.IsEnabled = FirstNameBox.Text.Trim().Length > 0;
        InfoTitle.Text = edit ? Helpers.Loc.T("text.editContact") : Helpers.Loc.T("text.newContact");
        ContactInfoView.Visibility = Visibility.Collapsed;
        NewContactView.Visibility = Visibility.Visible;
        GalleryView.Visibility = Visibility.Collapsed;
        DisappearingView.Visibility = Visibility.Collapsed;
        ChatStarredView.Visibility = Visibility.Collapsed;
        InfoCloseIcon.Glyph = "\uE711";
        SearchView.Visibility = Visibility.Collapsed;
        MessageInfoView.Visibility = Visibility.Collapsed;
        InfoPanel.Visibility = Visibility.Visible;
        PlaceInfoPanel();
        FirstNameBox.Focus(FocusState.Programmatic);
    }

    private void ContactName_TextChanged(object sender, TextChangedEventArgs e) =>
        SaveContactButton.IsEnabled = FirstNameBox.Text.Trim().Length > 0;

    private void SaveContact_Click(object sender, RoutedEventArgs e)
    {
        if (_infoChat is not { } chat) return;
        ViewModel.SaveContact(chat, FirstNameBox.Text.Trim(), LastNameBox.Text.Trim(), SyncToPhoneSwitch.IsOn);
        if (_newContactFromInfo) OpenInfo();
        else CloseInfo();
    }
}
