using System.Windows;
using System.Windows.Input;
using PowerMIDI.Behaviors;
using PowerMIDI.Core;
using PowerMIDI.ViewModels;

namespace PowerMIDI;

// PowerMIDI — MIDI file player and editor for sound modules: GM / GM2 / GS / XG / MT-32.
// The logic is in the view models (ViewModels\); the window only provides what is purely visual:
// dialog boxes, drag and drop, keyboard shortcuts, the position bar and its own position and size
// (saved with the other settings in PowerMIDI.ini, next to the program).
public partial class MainWindow : Window, IMainView
{
    static readonly string BaseDir = AppContext.BaseDirectory;
    static readonly string SettingsPath = Path.Combine(BaseDir, "PowerMIDI.ini");

    readonly MainViewModel vm;
    MediaKeys mediaKeys;   // media keys of the keyboard, also when the window is in the background

    public MainWindow(string[] paths)
    {
        InitializeComponent();
        // Title with the version of the program (<Version> in PowerMIDI.csproj): "PowerMIDI 1.0.1", or "PowerMIDI 1.1" for 1.1.0.
        var version = typeof(MainWindow).Assembly.GetName().Version;
        Title = $"PowerMIDI {version.Major}.{version.Minor}" + (version.Build > 0 ? $".{version.Build}" : "");
        AboutTitle.Text = Title;
        // Position bar: a click on the track is handled by the slider itself (IsMoveToPointEnabled), so handlers set
        // in XAML would miss it; without IsSeeking, the timer would put the bar back before the button is released.
        PositionBar.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnPositionMouseDown), true);
        PositionBar.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnPositionMouseUp), true);
        PositionBar.PreviewMouseRightButtonDown += OnPositionRightClick;
        // Names of the instruments (instruments folder): a damaged file is said, and the instruments are then shown by
        // their numbers.
        InstrumentDefinitions defs;
        try { defs = InstrumentDefinitions.Load(Path.Combine(BaseDir, "instruments")); }
        catch (Exception ex)
        {
            MessageBox.Show($"Instrument names not read (instruments folder): {ex.Message}", "PowerMIDI", MessageBoxButton.OK, MessageBoxImage.Warning);
            defs = new InstrumentDefinitions();
        }
        vm = new MainViewModel(this, defs);
        DataContext = vm;
        vm.Library.PropertyChanged += OnLibraryChanged;
        // The list of the SoundFonts placed again when the columns of the playlist or the window change (AlignSoundFontBox).
        if (PlaylistView.View is System.Windows.Controls.GridView playlistGrid)
        {
            foreach (var column in playlistGrid.Columns)
                ((System.ComponentModel.INotifyPropertyChanged)column).PropertyChanged += (_, _) => AlignSoundFontBox();
            playlistGrid.Columns.CollectionChanged += (_, _) => AlignSoundFontBox();
        }
        Loaded += (_, _) => AlignSoundFontBox();
        SizeChanged += (_, _) => AlignSoundFontBox();

        Run(ImportSettings);
        Run(vm.UpdatePortList);
        // First launch: creates PowerMIDI.ini right away (once the window is shown, to get its size).
        if (!File.Exists(SettingsPath))
            ContentRendered += (_, _) => Run(() => { if (!File.Exists(SettingsPath)) SaveSettings(); });
        if (paths.Length > 0) Loaded += (_, _) => Run(() => vm.AddFiles(paths));
        SourceInitialized += (_, _) => Run(() => mediaKeys = new MediaKeys(this, key => Run(() => MediaCommand(key)?.Execute(null))));
        vm.Start();
    }

    // Files opened while PowerMIDI was already running (Explorer, command line): the window comes to the front, the
    // files replace the playlist and the first one plays.
    public void OpenFromOtherLaunch(string[] paths)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (paths.Length > 0) Run(() => vm.OpenFiles(paths));
    }

    void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { ShowError(ex); }
    }

    // ---------- View events ----------

    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) Run(() => vm.AddFiles((string[])e.Data.GetData(DataFormats.FileDrop)));
    }

    // ---------- Library tab ----------

    // Search and played lists: the Folder column shown, the Title one narrower (a GridViewColumn has no DataContext of
    // its own to bind them).
    void OnLibraryChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LibraryViewModel.IsFlat)) return;
        LibraryTitleColumn.Width = vm.Library.TitleColumnWidth;
        LibraryFolderColumn.Width = vm.Library.FolderColumnWidth;
    }

    // The row selected by the view model (a random file): kept visible.
    void OnLibrarySelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (LibraryView.SelectedItem != null) LibraryView.ScrollIntoView(LibraryView.SelectedItem);
    }

    void OnLibraryItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListViewItem { DataContext: LibraryRow row }) return;
        vm.Library.OpenCommand.Execute(row);
        e.Handled = true;
    }

    // The menu of the list: Add to playlist for files and folders (their files, see LibraryViewModel.AddToPlaylist), Play
    // and Favorite for files only (greyed with folders only); not opened with nothing selected. The item is known by its
    // name: the commands of the menu are bound only once it has been shown (not yet at its first opening).
    void OnLibraryContextMenuOpening(object sender, System.Windows.Controls.ContextMenuEventArgs e)
    {
        var rows = LibraryView.SelectedItems.OfType<LibraryRow>().ToList();
        if (rows.Count == 0) { e.Handled = true; return; }
        bool hasFile = rows.Any(r => !r.IsFolder);
        foreach (var item in LibraryView.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>())
            item.IsEnabled = hasFile || item == LibraryAddMenuItem;
    }

    // Enter: opens the selected row (folder entered, file played); Backspace: parent folder.
    void OnLibraryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && LibraryView.SelectedItem is LibraryRow row) vm.Library.OpenCommand.Execute(row);
        else if (e.Key == Key.Back) vm.Library.UpCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    void OnLibraryHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.GridViewColumnHeader { Column.Header: string header }) Run(() => vm.Library.SortBy(header));
    }

    void OnLibraryStarClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryRow row } && !row.IsFolder)
        {
            vm.Library.FavoriteCommand.Execute(row);
            e.Handled = true;
        }
    }

    // Files dragged from the list to the playlist (taken from the zip at the start of the drag; dropped as files).
    Point libraryDragStart;
    bool libraryPressed;

    void OnLibraryMouseDown(object sender, MouseButtonEventArgs e)
    {
        libraryDragStart = e.GetPosition(LibraryView);
        libraryPressed = System.Windows.Controls.ItemsControl.ContainerFromElement(LibraryView, e.OriginalSource as DependencyObject) is System.Windows.Controls.ListViewItem;
    }

    void OnLibraryMouseMove(object sender, MouseEventArgs e)
    {
        if (!libraryPressed || e.LeftButton != MouseButtonState.Pressed) { libraryPressed = false; return; }
        var moved = e.GetPosition(LibraryView) - libraryDragStart;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        libraryPressed = false;
        var paths = vm.Library.FilesFor(LibraryView.SelectedItems);
        if (paths == null) return;
        DragDrop.DoDragDrop(LibraryView, new DataObject(DataFormats.FileDrop, paths.ToArray()), DragDropEffects.Copy);
    }

    // ---------- Playlist: moving tracks ----------

    const string TracksFormat = "PowerMIDI.Tracks";   // tracks dragged inside the list (files from Explorer: FileDrop)
    Point dragStart;
    PlaylistItem dragItem;        // the row pressed
    bool keepSelection;           // pressed on a row of a multiple selection: kept for the drag, set on release

    PlaylistItem RowAt(DependencyObject source) =>
        System.Windows.Controls.ItemsControl.ContainerFromElement(PlaylistView, source) is System.Windows.Controls.ListViewItem row ? row.DataContext as PlaylistItem : null;

    void OnPlaylistMouseDown(object sender, MouseButtonEventArgs e)
    {
        dragStart = e.GetPosition(PlaylistView);
        dragItem = RowAt(e.OriginalSource as DependencyObject);
        keepSelection = dragItem != null && PlaylistView.SelectedItems.Count > 1 && PlaylistView.SelectedItems.Contains(dragItem) &&
                        e.ClickCount == 1 && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;
        if (keepSelection) e.Handled = true;   // otherwise the click would keep this row only
    }

    void OnPlaylistMouseUp(object sender, MouseButtonEventArgs e)
    {
        // A click without drag on a row of a multiple selection: that row only, as a click does.
        if (keepSelection && dragItem != null) { PlaylistView.SelectedItems.Clear(); PlaylistView.SelectedItem = dragItem; }
        keepSelection = false;
        dragItem = null;
    }

    void OnPlaylistMouseMove(object sender, MouseEventArgs e)
    {
        if (dragItem == null || e.LeftButton != MouseButtonState.Pressed) return;
        var moved = e.GetPosition(PlaylistView) - dragStart;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (!PlaylistView.SelectedItems.Contains(dragItem)) PlaylistView.SelectedItem = dragItem;
        var tracks = PlaylistView.SelectedItems.Cast<PlaylistItem>().ToList();
        keepSelection = false;
        dragItem = null;
        DragDrop.DoDragDrop(PlaylistView, new DataObject(TracksFormat, tracks), DragDropEffects.Move);
    }

    // Place of a drop: before the row under the mouse, after it in its lower half; below the rows: at the end.
    int DropIndex(DragEventArgs e)
    {
        if (System.Windows.Controls.ItemsControl.ContainerFromElement(PlaylistView, e.OriginalSource as DependencyObject) is not System.Windows.Controls.ListViewItem row) return vm.Playlist.Count;
        int index = PlaylistView.ItemContainerGenerator.IndexFromContainer(row);
        return e.GetPosition(row).Y > row.ActualHeight / 2 ? index + 1 : index;
    }

    void OnPlaylistDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(TracksFormat)) return;   // files: the window takes them
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    void OnPlaylistDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(TracksFormat) is not List<PlaylistItem> tracks) return;
        e.Handled = true;
        Run(() => vm.MoveTracks(tracks, DropIndex(e)));
        PlaylistView.ScrollIntoView(tracks[0]);
    }

    // Ctrl+Up / Ctrl+Down: the selected tracks one row up / down (before the list moves its focus).
    void OnPlaylistKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || e.Key is not (Key.Up or Key.Down)) return;
        var selected = PlaylistView.SelectedItems.Cast<PlaylistItem>().ToList();
        (e.Key == Key.Up ? vm.MoveUpCommand : vm.MoveDownCommand).Execute(selected);
        if (selected.Count > 0) PlaylistView.ScrollIntoView(e.Key == Key.Up ? selected.MinBy(vm.Playlist.IndexOf) : selected.MaxBy(vm.Playlist.IndexOf));
        e.Handled = true;
    }

    // Shortcuts handled before the focused control (so that Space does not click the focused button).
    // Keyboard mode (a channel number clicked in the Mixer): letters play notes, Esc stops the mode.
    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Typing in a text box (search of the instrument list): no shortcut, no keyboard notes.
        if (e.OriginalSource is System.Windows.Controls.TextBox) return;
        if (vm.KeyboardChannel >= 0 && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
        {
            if (e.Key == Key.Escape) { Run(() => vm.ToggleKeyboardChannel(vm.KeyboardPort, vm.KeyboardChannel)); e.Handled = true; return; }
            bool used = false;
            Run(() => used = vm.KeyboardKeyDown(PhysicalKeys.ScanCode(e.Key), e.IsRepeat));
            if (used) { e.Handled = true; return; }
        }
        var command = e.Key == Key.Space ? vm.PlayPauseCommand : MediaCommand(e.Key);
        if (command == null) return;
        command.Execute(null);
        e.Handled = true;
    }

    // Media keys: in the window, and from anywhere (MediaKeys).
    ICommand MediaCommand(Key key) => key switch
    {
        Key.MediaPlayPause => vm.PlayPauseCommand,
        Key.MediaNextTrack => vm.NextCommand,
        Key.MediaPreviousTrack => vm.PreviousCommand,
        Key.MediaStop => vm.StopCommand,
        _ => null,
    };

    // Playlist: the File column takes the width the other columns leave in the visible part of the list (without the
    // vertical scroll bar when there is one), so that the columns end at its right edge. The visible width changes with
    // the size of the window and when the scroll bar appears or goes.
    void OnPlaylistScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange == 0 || e.OriginalSource is not System.Windows.Controls.ScrollViewer viewer ||
            PlaylistView.View is not System.Windows.Controls.GridView grid) return;
        double others = grid.Columns.Where(c => c != PlaylistFileColumn).Sum(c => c.Width);
        PlaylistFileColumn.Width = Math.Max(120, Math.Floor(viewer.ViewportWidth - others));
    }

    // The list of the SoundFonts (top row, SF2 mode) ends over the left edge of the last column of the playlist (Duration),
    // whatever the width of the window, the vertical scroll bar or the columns (resized, moved). Placed once the layout
    // is done (several changes at once: placed once).
    bool soundFontBoxQueued;

    void AlignSoundFontBox()
    {
        if (soundFontBoxQueued) return;
        soundFontBoxQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            soundFontBoxQueued = false;
            if (PlaylistView.View is not System.Windows.Controls.GridView { Columns.Count: > 1 } grid ||
                SoundFontBox.Parent is not FrameworkElement row || !row.IsLoaded || !PlaylistView.IsLoaded) return;
            double left = PlaylistView.BorderThickness.Left + PlaylistView.Padding.Left +
                          grid.Columns.Take(grid.Columns.Count - 1).Sum(c => c.ActualWidth);
            double x = PlaylistView.TranslatePoint(new Point(left, 0), row).X;
            SoundFontBox.Margin = new Thickness(0, 0, Math.Max(0, Math.Round(row.ActualWidth - x)), 0);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // The list of the SoundFonts opened: as wide as its longest name, in the font of the theme (SoundFontListWidth, the
    // least width of its items panel). Virtualized, it would otherwise take the width of the names on screen, changing
    // while scrolling. 16: the star of a favorite (ItemTemplate of the list); 12: the padding (5 + 5) and the frame
    // (1 + 1) of an item (ComboBoxItem style, Styles.xaml).
    void OnSoundFontListOpened(object sender, EventArgs e)
    {
        var typeface = new System.Windows.Media.Typeface(SoundFontBox.FontFamily, SoundFontBox.FontStyle, SoundFontBox.FontWeight, SoundFontBox.FontStretch);
        double pixelsPerDip = System.Windows.Media.VisualTreeHelper.GetDpi(SoundFontBox).PixelsPerDip;
        double widest = vm.SoundFonts.Items
            .Select(i => new System.Windows.Media.FormattedText(i.Text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                                                                typeface, SoundFontBox.FontSize, System.Windows.Media.Brushes.Black, pixelsPerDip)
                         .WidthIncludingTrailingWhitespace + (i.IsFavorite ? 16 : 0))
            .DefaultIfEmpty(0).Max();
        SoundFontBox.Resources["SoundFontListWidth"] = Math.Ceiling(widest) + 12;
    }

    bool themeReady;   // false while the theme list is filled at startup

    // Theme chosen in the About tab: applied at once and remembered.
    void OnThemeChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!themeReady || ThemeBox.SelectedItem is not string name || name == Themes.Current) return;
        Run(() =>
        {
            Themes.Apply(name);
            if (IsLoaded) SaveSettings();
        });
    }

    void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        bool used = false;
        Run(() => used = vm.KeyboardKeyUp(PhysicalKeys.ScanCode(e.Key)));
        if (used) e.Handled = true;
    }

    // Another window gets the focus: the notes held on the computer keyboard are released (their key up would be lost).
    void OnDeactivated(object sender, EventArgs e) => Run(vm.ReleaseKeyboardNotes);

    // Search box of an instrument list: focused when the list opens (after the list has focused its current item).
    void OnInstrumentSearchVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox box && box.IsVisible)
            Dispatcher.BeginInvoke(() => { box.Focus(); Keyboard.Focus(box); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    // Search box: Enter chooses the first sound found, Down goes to the list, Escape closes it.
    void OnInstrumentSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox { DataContext: ChannelViewModel ch } box) return;
        var combo = box.TemplatedParent as System.Windows.Controls.ComboBox;
        switch (e.Key)
        {
            case Key.Enter:
                Run(() => ch.ChooseFirstMatch());
                if (combo != null) combo.IsDropDownOpen = false;
                e.Handled = true;
                break;
            case Key.Down:
                var item = combo?.ItemContainerGenerator.ContainerFromItem(ch.SelectedInstrument ?? ch.InstrumentItems.FirstOrDefault())
                           as System.Windows.Controls.ComboBoxItem
                           ?? combo?.ItemContainerGenerator.ContainerFromIndex(0) as System.Windows.Controls.ComboBoxItem;
                item?.Focus();
                e.Handled = true;
                break;
            case Key.Escape:
                if (combo != null) combo.IsDropDownOpen = false;
                e.Handled = true;
                break;
        }
    }

    // Double click on a row: plays that track. (A mouse binding on the list itself does not work on the
    // rows: they handle the click for the selection.)
    void OnPlaylistItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListViewItem { DataContext: PlaylistItem item }) return;
        vm.SelectedTrack = item;
        vm.PlaySelectedCommand.Execute(null);
        e.Handled = true;
    }

    // The playing track is selected by the view model: keep it visible.
    void OnPlaylistSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PlaylistView.SelectedItem != null) PlaylistView.ScrollIntoView(PlaylistView.SelectedItem);
    }

    // Position bar: the jump happens when the mouse button is released.
    void OnPositionMouseDown(object sender, MouseButtonEventArgs e) => vm.IsSeeking = true;
    void OnPositionMouseUp(object sender, MouseButtonEventArgs e) => vm.EndSeek();

    // Right click: the time under the mouse, for the loop menu.
    void OnPositionRightClick(object sender, MouseButtonEventArgs e)
    {
        double width = PositionBar.ActualWidth;
        if (width > 0) vm.PrepareLoopMenu(Math.Clamp(e.GetPosition(PositionBar).X / width, 0, 1) * PositionBar.Maximum);
    }

    // Link of the About tab: opened in the default browser.
    void OnLinkNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
        e.Handled = true;
    }

    void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // Closing with unsaved settings: same question as when changing tracks.
        bool keepOpen = false;
        try { keepOpen = !vm.ConfirmLeaveSettings(); } catch { }
        if (keepOpen) { e.Cancel = true; return; }
        try { SaveSettings(); } catch { }
        CloseEventEditor();
        mediaKeys?.Dispose();   // the media keys back to the other programs
        vm.Shutdown();
    }

    // ---------- IMainView ----------

    public IReadOnlyList<string> PickMidiFiles(string initialFolder)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            // MIDI files and tracker modules (converted when played, with the SoundFont engine: ModuleConverter).
            Filter = "MIDI and module files|*.mid;*.midi;*.kar;*.rmi;*.mod;*.xm;*.s3m;*.it;*.umx" +
                     "|MIDI files (*.mid;*.midi;*.kar;*.rmi)|*.mid;*.midi;*.kar;*.rmi|Module files (*.mod;*.xm;*.s3m;*.it;*.umx)|*.mod;*.xm;*.s3m;*.it;*.umx|All files|*.*",
            Multiselect = true,
        };
        if (initialFolder != null) dlg.InitialDirectory = initialFolder;
        return Dialog(() => dlg.ShowDialog(this)) == true ? dlg.FileNames : null;
    }

    public string PickFolder(string initialFolder)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Folder of MIDI files (subfolders included)" };
        if (initialFolder != null) dlg.InitialDirectory = initialFolder;
        return Dialog(() => dlg.ShowDialog(this)) == true ? dlg.FolderName : null;
    }

    public string PickSaveFile(string initialFolder, string fileName)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "MIDI file (*.mid)|*.mid",
            InitialDirectory = initialFolder,
            FileName = fileName,
            OverwritePrompt = true,
        };
        return Dialog(() => dlg.ShowDialog(this)) == true ? dlg.FileName : null;
    }

    public void ShowMessage(string text) => Dialog(() => MessageBox.Show(this, text, "PowerMIDI"));

    public void ShowError(Exception ex) => Dialog(() => MessageBox.Show(this, ex.Message, "PowerMIDI", MessageBoxButton.OK, MessageBoxImage.Error));

    public bool? AskYesNoCancel(string text) =>
        Dialog(() => MessageBox.Show(this, text, "PowerMIDI", MessageBoxButton.YesNoCancel, MessageBoxImage.Question)) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };

    // Shows a dialog of this window. The Event Editor pinned (kept on top) is not while it is open: otherwise it could
    // hide the dialog (this window not on top), e.g. the question of the unsaved settings on closing.
    internal T Dialog<T>(Func<T> show)
    {
        bool pinned = eventWindow?.Topmost == true;
        if (pinned) eventWindow.Topmost = false;
        try { return show(); }
        finally { if (pinned && eventWindow != null) eventWindow.Topmost = true; }
    }

    public void SetBusy(bool busy) => Cursor = busy ? Cursors.Wait : null;

    // Event Editor: one window, of its own (not kept above this one), closed with this one.
    EventEditorWindow eventWindow;
    bool eventWindowTopmost;   // its pin button (kept on top), for the next opening while PowerMIDI runs

    public void ShowEventEditor(EventEditorViewModel editor, Action closed)
    {
        if (eventWindow != null) { eventWindow.Activate(); return; }
        eventWindow = new EventEditorWindow(editor) { Topmost = eventWindowTopmost };
        eventWindow.Closed += (_, _) => { eventWindowTopmost = eventWindow.Topmost; eventWindow = null; closed(); };
        eventWindow.Show();
    }

    void CloseEventEditor() => eventWindow?.Close();

    // ---------- PowerMIDI settings (PowerMIDI.ini, next to the program) ----------

    // Writes the current settings. Called on close and when a port is chosen.
    public void SaveSettings()
    {
        var ini = new IniFile();
        vm.WriteSettings(ini);
        // Maximized window: remember the "normal" size for restoring.
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        ini.Set("Window", "Left", (int)bounds.Left);
        ini.Set("Window", "Top", (int)bounds.Top);
        ini.Set("Window", "Width", (int)bounds.Width);
        ini.Set("Window", "Height", (int)bounds.Height);
        ini.Set("Window", "Maximized", WindowState == WindowState.Maximized ? 1 : 0);
        ini.Set("Window", "Theme", Themes.Current);
        ini.Write(SettingsPath, "PowerMIDI settings (written on close).");
    }

    // Position of the window at the first start (its size is the one of the XAML).
    const double DefaultLeft = 312, DefaultTop = 270;

    // Applies PowerMIDI.ini at startup. Any missing or invalid value is ignored.
    void ImportSettings()
    {
        var ini = IniFile.Read(SettingsPath);
        vm.LoadSettings(ini);

        // Position and size: only if the window stays visible on one of the current screens.
        if (ini.GetInt("Window", "Left") is int left && ini.GetInt("Window", "Top") is int top &&
            ini.GetInt("Window", "Width") is int width && ini.GetInt("Window", "Height") is int height &&
            width >= MinWidth && height >= MinHeight)
        {
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                  SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (screen.IntersectsWith(new Rect(left, top, width, height)))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left; Top = top; Width = width; Height = height;
            }
        }
        // No position remembered (first start): the default one if the window fits there on the main screen,
        // otherwise centered (WindowStartupLocation of the XAML).
        else if (SystemParameters.WorkArea.Contains(new Rect(DefaultLeft, DefaultTop, Width, Height)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = DefaultLeft; Top = DefaultTop;
        }
        if (ini.Get("Window", "Maximized") == "1") WindowState = WindowState.Maximized;

        // Color theme (About tab); a missing or unknown name gives the default theme.
        Themes.Apply(ini.Get("Window", "Theme"));
        ThemeBox.ItemsSource = Themes.Names;
        ThemeBox.SelectedItem = Themes.Current;
        themeReady = true;
    }
}
