using System.Collections;
using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using Melanchall.DryWetMidi.Multimedia;
using PowerMIDI.Core;

namespace PowerMIDI.ViewModels;

// Main view model: playlist, playback, MIDI port, mode, master volume and playback settings.
// It owns the mixer and effects view models; saving the MIDI file is in MainViewModel.Save.cs.
// - Playlist (drag and drop, files, folders), autoplay of the first added file, shuffle,
//   repeat (playlist / track), master volume.
// - Mode detected (last reset in the file, Auto) or chosen in the list, which forces it on the file: the SysEx of the other
//   modes are then ignored (and removed by the save).
public sealed partial class MainViewModel : ObservableObject
{
    const string GlyphPlay = "";
    const string GlyphPause = "";

    readonly IMainView view;
    readonly InstrumentDefinitions defs;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly DispatcherTimer ledTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    readonly Random random = new();

    IOutputDevice output;            // the MIDI port, or the SoundFont engine
    string outputName;               // its name in the port list (set while the SoundFont engine loads, output still null)
    Playback playback;
    PlaylistItem current;            // playlist item currently playing
    string state = "stopped";        // stopped | playing | paused
    string settingsFile;             // file the manual settings apply to
    bool prompting;                  // true while the confirmation prompt is shown
    string savedPort;                // port remembered in PowerMIDI.ini
    string lastFolder;
    bool updatingPorts, updatingPosition;

    public MainViewModel(IMainView view, InstrumentDefinitions defs)
    {
        this.view = view;
        this.defs = defs;
        Mixer = new MixerViewModel(defs, () => output, s => Status = s, view.ShowError) { OtherPorts = () => otherPorts };
        Effects = new EffectsViewModel(defs, () => output, view.ShowError);
        Effects.RestartEngine = () => Run(() => OnEngineSettingChanged(true));   // the limiter (Global page)
        Library = new LibraryViewModel(view, Path.Combine(AppContext.BaseDirectory, "library"), s => Status = s,
                                       path => Run(() => PlayFromLibrary(path)), paths => Run(() => AddFiles(paths)));
        SoundFonts = new SoundFontsViewModel(path => Run(() => OnSoundFontChosen(path)),
                                             restart => Run(() => OnEngineSettingChanged(restart)));

        AddFilesCommand = Command(AddFilesFromDialog);
        AddFolderCommand = Command(AddFolderFromDialog);
        RemoveCommand = new RelayCommand(p => Run(() => Remove(p as IList)));
        MoveUpCommand = new RelayCommand(p => Run(() => MoveBy(p as IList, -1)));
        MoveDownCommand = new RelayCommand(p => Run(() => MoveBy(p as IList, 1)));
        ClearCommand = Command(() => ClearPlaylist());
        SaveCommand = Command(() => SaveModifiedMidi());
        SaveAsCommand = Command(() => SaveModifiedMidi(ask: true));
        RefreshPortsCommand = Command(UpdatePortList);
        PlaySelectedCommand = Command(() => { if (SelectedTrack != null) StartTrack(SelectedTrack); });
        PlayPauseCommand = Command(TogglePlayPause);
        SetLoopStartCommand = Command(() => SetLoopPoint(MidiTools.LoopPoint.Start, menuBarStart));
        SetLoopEndCommand = Command(() => SetLoopPoint(MidiTools.LoopPoint.End, menuBarEnd));
        RemoveLoopCommand = Command(() => SetLoopPoint(MidiTools.LoopPoint.None, null));
        SetTempLoopStartCommand = Command(() => SetTempLoopPoint(MidiTools.LoopPoint.Start, menuBarStart));
        SetTempLoopEndCommand = Command(() => SetTempLoopPoint(MidiTools.LoopPoint.End, menuBarEnd));
        RemoveTempLoopCommand = Command(() => SetTempLoopPoint(MidiTools.LoopPoint.None, null));
        StopCommand = Command(Stop);
        NextCommand = Command(() => MoveTrack(1));
        PreviousCommand = Command(Previous);
        RepeatCommand = Command(() => RepeatMode = RepeatMode switch { 0 => 2, 2 => 1, _ => 0 });   // off → track → playlist → off
        EventsCommand = Command(OpenEventEditor);
        MuteCommand = Command(ToggleMute);
        MixerAppendCommand = Command(MixerAppend);
        CancelInsertCommand = Command(CancelInsert);

        Mixer.KeyboardToggle = (p, c) => Run(() => ToggleKeyboardChannel(p, c));

        // Not again while a tick is still running: its error message is open (the timer goes on meanwhile), and an error
        // that comes back at each tick would otherwise open one message after the other.
        bool ticking = false;
        timer.Tick += (_, _) =>
        {
            if (ticking) return;
            ticking = true;
            try { Run(OnTimer); }
            finally { ticking = false; }
        };
        ledTimer.Tick += (_, _) =>
        {
            try { Mixer.UpdateLeds(state == "playing", KeyboardLedChannel, keyboardPort); UpdateDisplayDots(); UpdateLyrics(); UpdatePositionBar(); UpdateMixerSliders(); }
            catch (Exception ex) { ReportDisplayError(ex); }
        };
    }

    // An error of the display update (LEDs, screen, lyrics, position bar, sliders): the playback goes on, the error is
    // said once in the status line (it would come back at each tick, many times a second).
    bool displayErrorShown;

    void ReportDisplayError(Exception ex)
    {
        if (displayErrorShown) return;
        displayErrorShown = true;
        Status = $"Display update error: {ex.Message}";
    }

    RelayCommand Command(Action action) => new(() => Run(action));

    // Runs an action; an error is shown instead of crashing.
    void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { view.ShowError(ex); }
    }

    public MixerViewModel Mixer { get; }
    public EffectsViewModel Effects { get; }
    public LibraryViewModel Library { get; }
    public SoundFontsViewModel SoundFonts { get; }

    // Tab of the right panel: 0 = Mixer, 1 = Effects, 2 = Library, 3 = SoundFonts, 4 = About.
    int selectedTab;
    public int SelectedTab { get => selectedTab; set => Set(ref selectedTab, value); }
    public ObservableCollection<PlaylistItem> Playlist { get; } = new();

    public ICommand AddFilesCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand RemoveCommand { get; }       // parameter: the selected items
    public ICommand MoveUpCommand { get; }       // Ctrl+Up / Ctrl+Down: the selected items one row up / down
    public ICommand MoveDownCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand SaveAsCommand { get; }       // right click on the Save button: always asks where to save
    public ICommand RefreshPortsCommand { get; }
    public ICommand PlaySelectedCommand { get; }
    public ICommand PlayPauseCommand { get; }
    public ICommand SetLoopStartCommand { get; }   // menu of the position bar (MainViewModel.Loop.cs)
    public ICommand SetLoopEndCommand { get; }
    public ICommand RemoveLoopCommand { get; }
    public ICommand SetTempLoopStartCommand { get; }   // temporary loop: in memory only (MainViewModel.Loop.cs)
    public ICommand SetTempLoopEndCommand { get; }
    public ICommand RemoveTempLoopCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand RepeatCommand { get; }
    public ICommand EventsCommand { get; }       // Event Editor window
    public ICommand MuteCommand { get; }         // click on the speaker icon of the volume
    public ICommand MixerAppendCommand { get; }  // Append of the Mixer / Effects tabs (MainViewModel.MixerAppend.cs)
    public ICommand CancelInsertCommand { get; }

    string status = "Drop MIDI files or folder onto window.";
    public string Status { get => status; set => Set(ref status, value); }

    PlaylistItem selectedTrack;
    public PlaylistItem SelectedTrack { get => selectedTrack; set => Set(ref selectedTrack, value); }

    public void Start()
    {
        timer.Start();
        ledTimer.Start();
        try { Library.Load(); }
        catch (Exception ex) { Status = $"Library: {ex.Message}"; }
    }

    // Closing: the timers stop, playback stops and the port is released; then the conversions of the modules are deleted
    // (the engine no longer has their SoundFonts open).
    public void Shutdown()
    {
        timer.Stop();
        ledTimer.Stop();
        ChannelMixer.Device = null;
        try { StopTrack(); } catch { }
        engineLoad++;   // a SoundFont still loading is dropped when it ends
        output?.Dispose();
        output = null;
        try { ModuleConverter.ClearCache(AppContext.BaseDirectory); } catch { }
    }

    // ---------- Settings (PowerMIDI.ini) ----------

    // The mode, the XG voice map and GS default map, the "Sliders" menu, shuffle and repeat are not remembered:
    // PowerMIDI starts in Auto (the file's choices), on Volume (CC7), without shuffle nor repeat.
    public void LoadSettings(IniFile ini)
    {
        savedPort = ini.Get("MIDI", "Port");
        if (savedPort == "") savedPort = null;
        lastFolder = ini.Get("Playback", "LastFolder");
        if (ini.GetInt("Playback", "MasterVolume") is int volume && volume is >= 0 and <= 127) MasterVolume = volume;
        Library.LoadSettings(ini);
        SoundFonts.LoadSettings(ini);
    }

    public void WriteSettings(IniFile ini)
    {
        ini.Set("MIDI", "Port", savedPort ?? outputName ?? "");
        ini.Set("Playback", "MasterVolume", (int)MasterVolume);
        ini.Set("Playback", "LastFolder", lastFolder ?? "");
        Library.WriteSettings(ini);
        SoundFonts.WriteSettings(ini);
    }

    // ---------- MIDI port ----------

    IReadOnlyList<string> ports = Array.Empty<string>();
    public IReadOnlyList<string> Ports { get => ports; private set => Set(ref ports, value); }

    string selectedPort;
    public string SelectedPort
    {
        get => selectedPort;
        set
        {
            if (!Set(ref selectedPort, value)) return;
            Run(() =>
            {
                // Chosen by hand: this is the port to remember. (An automatic choice, when the remembered port is
                // missing, does not overwrite it.)
                if (!updatingPorts && value != null)
                {
                    savedPort = value;
                    view.SaveSettings();
                }
                OpenPort(value);
            });
        }
    }

    // Selected port: the one already open, otherwise the last chosen one (PowerMIDI.ini) if connected,
    // otherwise the preferred port (Sound Canvas, then the Windows GS synth). The SoundFont engine comes last, when its
    // library is next to the program.
    public void UpdatePortList()
    {
        var names = MidiTools.GetOutputNames().ToList();
        if (SoundFontOutput.IsAvailable) names.Add(SoundFontOutput.PortName);
        var selected = outputName != null ? outputName
                     : savedPort != null && names.Contains(savedPort) ? savedPort
                     : MidiTools.GetPreferredOutput(names);
        updatingPorts = true;
        try
        {
            Ports = names;
            SelectedPort = selected;
        }
        finally { updatingPorts = false; }
        if (!string.IsNullOrEmpty(savedPort) && !names.Contains(savedPort))
            Status = $"Port '{savedPort}' not found (unplugged?): using '{selected}' for now.";
    }

    // soundFont: with the engine, the SoundFont to load (null: the one of the track loaded, see OpenSoundFontEngine).
    void OpenPort(string name, SoundFontFinder.Result soundFont = null)
    {
        if (string.IsNullOrEmpty(name) || name == outputName) return;
        // Playback stopped as by the Stop button (back to the start), not restarted on the new port: the user starts it
        // when the module is ready.
        Stop();
        ClosePort();   // the port asked for may be gone (unplugged): never left with the closed one
        IsSoundFontEngine = name == SoundFontOutput.PortName;
        ShowStandard(modeStandard);   // SF2 with the engine, the mode's standard on a module
        if (IsSoundFontEngine)
        {
            outputName = name;
            OpenSoundFontEngine(soundFont);
            return;
        }
        playWhenReady = null;   // a file waiting for the engine: not played on this port
        output = OutputDevice.GetByName(name);
        outputName = name;
        PortOpened();
        Status = "";   // the port is shown in its list
    }

    void ClosePort()
    {
        ForgetOtherPorts();   // it sends to this port
        ChannelMixer.Device = null;
        engineLoad++;   // a SoundFont still loading is dropped when it ends
        engineLoading = false;
        var old = output;
        output = null;
        outputName = null;
        old?.Dispose();
        SoundFonts.EngineState = "—";
        SoundFonts.EngineToolTip = "Engine stopped";
        SoundFonts.DelayText = null;
        SoundFonts.SetUsed(null, null);   // the list shows the one chosen again
    }

    void PortOpened()
    {
        ChannelMixer.Device = output;   // for resending after a reset sent by the file
        ChannelMixer.SetMasterVolume(output, (int)MasterVolume);
        ApplyMixerState();
    }

    // ---------- SoundFont engine ----------

    // The SoundFont engine is the MIDI port: the list of the SoundFonts in place of the Mode list (the mode is imposed),
    // the SoundFonts tab shown (otherwise a message there).
    bool isSoundFontEngine;
    public bool IsSoundFontEngine
    {
        get => isSoundFontEngine;
        private set { if (Set(ref isSoundFontEngine, value)) SoundFonts.IsEngine = value; }
    }

    // Standard of the Mixer and Effects tabs: SF2 with the SoundFont engine (the names and lists of its SoundFont's
    // presets), otherwise the mode's (the file's in Auto). The mode still applies inside (ChannelMixer: resets, SysEx
    // of the file).
    string modeStandard = MidiTools.DefaultStandard;

    void ShowStandard(string std)
    {
        modeStandard = std;
        var shown = IsSoundFontEngine ? InstrumentDefinitions.Sf2Standard : std;
        Mixer.Standard = shown;
        Effects.Standard = shown;
    }

    int engineLoad;   // number of the last load asked: a load that ends after another port or file was chosen is dropped
    PlaylistItem playWhenReady;   // asked to play while the engine was loading: played once it is ready (if still in the playlist)
    double playWhenReadyFrom;     // from that position (s)
    string confirmedPath;         // track whose start was confirmed (unsaved settings left) before it waited for the engine
    SoundFontFinder.Result engineSoundFont;   // SoundFont the engine has (or loads), and how it was found
    bool engineLoading;                       // the engine is being created (its SoundFont loading)
    string engineDetails;                     // FluidSynth version, audio output… (see ShowEngineRunning)
    (string Track, string SoundFont)? soundFontChoice;   // a SoundFont chosen in the list for the track loaded

    // SoundFont of a track: the one chosen in the list for it (see OnSoundFontChosen), otherwise as SoundFontFinder finds
    // it: its SF_BANK tag (unless not read: SoundFonts tab), a .sf2 next to it, or the one chosen for the files without
    // their own. No track: the latter. midi: the track already read (null: read here, for its tag).
    SoundFontFinder.Result SoundFontFor(PlaylistItem item, MidiFile midi = null)
    {
        if (item == null) return new SoundFontFinder.Result(SoundFonts.DefaultPath, SoundFontFinder.Source.Default);
        if (soundFontChoice is { } choice && SamePath(choice.Track, item.Path)) return new SoundFontFinder.Result(choice.SoundFont, SoundFontFinder.Source.Chosen);
        if (!SoundFonts.ReadTag) midi = null;
        else if (midi == null)
            try { midi = ReadTrackFile(item.Path); }
            catch (Exception) { }   // unreadable: no tag (its error is shown when it is played)
        return SoundFontFinder.Find(item.Path, midi, SoundFonts.Folder, SoundFonts.DefaultPath);
    }

    // The engine running, for the SoundFonts tab: the voices playing (then every timer tick, see OnTimer), and in the
    // tooltip its SoundFont, how it was found, and engineDetails.
    void ShowEngineRunning()
    {
        if (engineSoundFont?.Path is not { } path) return;
        ShowVoices();
        SoundFonts.EngineToolTip = $"Running: {Path.GetFileName(path)} · {engineSoundFont.FromText} {engineDetails}";
        SoundFonts.SetUsed(path, engineSoundFont.FromText);
    }

    // Voices playing now (a note may use several: stereo samples, layers; at most the polyphony).
    void ShowVoices()
    {
        if (output is SoundFontOutput engine) SoundFonts.EngineState = engine.ActiveVoices.ToString();
    }

    // SF2 mode, a track about to start: false if its SoundFont is not the engine's. The engine then loads it (playback
    // stopped), and the track starts once it is ready (from the same position).
    bool EngineReadyFor(PlaylistItem item, MidiFile midi, double from)
    {
        if (!IsSoundFontEngine) return true;
        var wanted = SoundFontFor(item, midi);
        bool same = SamePath(wanted.Path, engineSoundFont?.Path);
        if (same && output != null)
        {
            engineSoundFont = wanted;   // the same file, maybe found otherwise (its tag, after a save)
            ShowEngineRunning();
            return true;
        }
        playWhenReady = item;
        playWhenReadyFrom = from;
        confirmedPath = item.Path;
        if (!same || !engineLoading)   // another SoundFont, or the same one that could not be loaded: (again) loaded
        {
            Stop();
            ClosePort();
            outputName = SoundFontOutput.PortName;
            OpenSoundFontEngine(wanted);
        }
        return false;
    }

    // The engine is created and its SoundFont loaded outside the interface's thread (a large one takes a few seconds).
    // Meanwhile there is no port (output null): nothing plays. target: the SoundFont to load (null: the current
    // track's, see SoundFontFor).
    async void OpenSoundFontEngine(SoundFontFinder.Result target = null)
    {
        target ??= SoundFontFor(current);
        engineSoundFont = target;
        var path = target.Path;
        var missingText = target.Missing != null ? $" — {SoundFontFinder.Tag} file not found: {target.Missing}" : "";
        if (path == null)
        {
            SoundFonts.EngineState = "—";
            SoundFonts.EngineToolTip = "Engine stopped: no SoundFont";
            Status = $"No SoundFont (.sf2) in {SoundFonts.Folder}{missingText}";
            return;
        }
        int load = ++engineLoad;
        engineLoading = true;
        var file = Path.GetFileName(path);
        SoundFonts.EngineState = "—";
        SoundFonts.EngineToolTip = $"Engine loading {file}…";
        SoundFonts.SetUsed(path, target.FromText);
        Status = $"Loading SoundFont {file}…";
        SoundFontOutput engine;
        IReadOnlyList<SoundFontPreset> presets;
        var options = SoundFonts.Options;
        try { (engine, presets) = await Task.Run(() => (new SoundFontOutput(path, options), ReadPresets(path))); }
        catch (Exception ex)
        {
            if (load != engineLoad) return;
            engineLoading = false;
            SoundFonts.EngineState = "—";
            SoundFonts.EngineToolTip = $"Engine stopped: {ex.Message}";
            SoundFonts.SetUsed(null, null);
            Status = ex.Message;
            return;
        }
        if (load != engineLoad) { engine.Dispose(); return; }
        engineLoading = false;
        Run(() =>
        {
            output = engine;
            SoundFontEffects.Apply(engine);   // its reverb and chorus, as set in the Effects tab
            defs.SetSoundFont(presets);   // the Mixer lists its presets
            Mixer.SoundFontChanged();
            Effects.Refresh();
            PortOpened();
            var driverName = SoundFontEngineOptions.Drivers.FirstOrDefault(d => d.Value == engine.DriverUsed).Text ?? engine.DriverUsed;
            var reordered = engine.ZonesReordered > 0 ? $" — {engine.ZonesReordered} zones read in SF2 order (key ranges out of place)" : "";
            engineDetails = $"(FluidSynth {SoundFontOutput.Version}, {driverName})" +
                            (engine.DriverUsed != options.Driver ? " — chosen output unavailable" : "") + reordered;
            ShowEngineRunning();
            Status = $"SoundFont {file} loaded ({target.FromText}){reordered}{missingText}";
            var pending = playWhenReady;
            playWhenReady = null;
            if (pending != null && Playlist.Contains(pending) && state == "stopped") StartTrack(pending, playWhenReadyFrom);
        });
    }

    // Presets of a SoundFont (none if it cannot be read: the Mixer then shows the GM names).
    static IReadOnlyList<SoundFontPreset> ReadPresets(string path)
    {
        try { return SoundFontInfo.Read(path).PresetList; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { return Array.Empty<SoundFontPreset>(); }
    }

    // A setting of the engine changed in the SoundFonts tab (remembered on close): one taken when FluidSynth is created
    // restarts the engine (playback stopped, as for another SoundFont); the others are given to it at once.
    void OnEngineSettingChanged(bool restart)
    {
        if (!IsSoundFontEngine) return;
        if (restart)
        {
            var name = outputName ?? SoundFontOutput.PortName;
            Stop();
            ClosePort();
            OpenPort(name);
            return;
        }
        if (output is SoundFontOutput engine)
        {
            var o = SoundFonts.Options;
            engine.SetInterpolation(o.Interpolation);
            engine.SetPolyphony(o.Polyphony);
        }
    }

    // A SoundFont chosen in the list: remembered (the one of the files without their own), and with the engine played at
    // once, the track loaded included (whatever SoundFont it finds: until another track starts, see StartTrack). As for
    // another mode, the track loaded is played again from its start (once the engine has loaded the SoundFont).
    void OnSoundFontChosen(string path)
    {
        view.SaveSettings();
        soundFontChoice = current != null ? (current.Path, path) : null;
        if (!IsSoundFontEngine) return;
        if (current != null) { StartTrack(current); return; }
        Stop();
        ClosePort();
        outputName = SoundFontOutput.PortName;
        OpenSoundFontEngine(new SoundFontFinder.Result(path, SoundFontFinder.Source.Chosen));
    }

    // Controllers, chosen instruments and fixed effects (start of track, seek, port change).
    void ApplyMixerState()
    {
        ChannelMixer.ApplyAll(output);
        ChannelMixer.ApplyVoiceMap(output);
        ChannelMixer.ApplyGsDefaultMap(output);
        ChannelMixer.ReapplyOverrides(output);
        ChannelMixer.ApplyEffects(output);
    }

    // ---------- Mode ----------

    // Auto, GS, XG, GM, GM2 or MT-32 (the items of the Mode menu).
    string selectedMode = "Auto";
    public string SelectedMode
    {
        get => selectedMode;
        set
        {
            if (!Set(ref selectedMode, value ?? "Auto")) return;
            Run(() =>
            {
                UpdateForceMode();
                if (current == null) { ApplyModeWithoutTrack(); return; }
                StartTrack(current);   // new mode applied right away: replay (same file: the other manual settings are kept)
                Status = isForced ? $"Mode {selectedMode} forced: file resets and SysEx of other modes ignored ('Save MIDI file…' writes file in this mode)"
                                  : $"File mode restored: {CurrentStandard}";
            });
        }
    }

    // No track loaded: the mixer and effects switch to the chosen mode right away (Auto: GM, the default when no file says otherwise, as at startup),
    // and the module receives the mode's reset, so that what is shown matches what it plays. Also when the track loaded
    // leaves the playlist (Remove, Clear): back to the state of a start without files (say false: the status line is
    // left to the caller).
    void ApplyModeWithoutTrack(bool say = true)
    {
        var std = selectedMode == "Auto" ? MidiTools.DefaultStandard : selectedMode;
        ChannelMixer.Mt32Mode = std == "MT-32";
        ChannelMixer.Gm2Mode = std == "GM2";
        ChannelMixer.XgMode = std == "XG";
        ChannelMixer.GsMode = std == "GS";
        if (output != null) MidiTools.SendReset(output, std);
        ChannelMixer.ResetChannelState(std == "XG");
        ShowStandard(std);
        if (output != null)
        {
            ChannelMixer.SetMasterVolume(output, (int)MasterVolume);
            ApplyMixerState();   // settings already chosen in the mixer / effects
        }
        Mixer.Refresh();
        Effects.Refresh();
        DisplayText = ModuleDisplay.Text;   // the screen emptied (ResetChannelState) at once, not at the next timer tick
        if (say) Status = output != null ? $"Mode {std}: reset sent to {outputName}" : $"Mode {std}";
    }

    // Forced mode: any mode chosen in the list other than Auto is forced on the file.
    bool isForced => selectedMode != "Auto";

    void SetModeQuietly(string mode) { selectedMode = mode; OnPropertyChanged(nameof(SelectedMode)); }

    void UpdateForceMode() => ChannelMixer.ForceMode = isForced;

    // ---------- Playlist ----------

    void UpdateNumbers()
    {
        for (int i = 0; i < Playlist.Count; i++)
        {
            var item = Playlist[i];
            item.Index = i + 1;
            item.Playing = item == current ? (state == "paused" ? "❚❚" : "▶") : "";
        }
    }

    // Adds files and folders (subfolders included) to the playlist. play: the first added file plays right away
    // (file opened from Explorer while PowerMIDI runs); otherwise only if nothing plays (stopped, not paused).
    // The rows come at once; the format and duration of each file need it read in full: a few files are read here, more
    // (a folder) in the background, their rows filled in as they are read, so that the window does not freeze.
    public void AddFiles(IEnumerable<string> paths, bool play = false)
    {
        var items = new List<PlaylistItem>();
        view.SetBusy(true);
        try
        {
            var files = new List<string>();
            foreach (var p in paths)
            {
                // Subfolders that cannot be read (no access) are left out; hidden and system files are taken, as before.
                if (Directory.Exists(p))
                    files.AddRange(Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                                            .Where(IsPlayable).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                else if (IsPlayable(p)) files.Add(p);
            }
            foreach (var f in files)
            {
                var full = Path.GetFullPath(f);
                // A module: its conversion if already made (see ModuleConverter), otherwise made when it is played.
                var item = ModuleConverter.IsModule(f)
                    ? new PlaylistItem { Name = Path.GetFileName(f), Path = ModuleConverter.Cached(full, AppContext.BaseDirectory) ?? full, Module = full }
                    : new PlaylistItem { Name = Path.GetFileName(f), Path = full, Library = Library.KeyOf(f) };
                Playlist.Add(item);
                items.Add(item);
            }
            UpdateNumbers();
            // In the background only with a window (its thread gets the results back); tests and few files: read here.
            bool background = items.Count >= BackgroundReadFrom && SynchronizationContext.Current != null;
            var added = $"{items.Count} file(s) added — {Playlist.Count} in playlist";
            if (background)
            {
                Status = $"{added} (reading formats and durations…).";
                ReadInfoInBackground(items, Status, $"{added}.");
            }
            else
            {
                foreach (var item in items) ApplyInfo(item, ReadInfo(item));
                Status = $"{added}.";
            }
        }
        finally { view.SetBusy(false); }

        // Nothing plays (no track loaded, end of the playlist, Stop): the first added file plays; a pause is kept (the
        // track paused is in progress), as a playback.
        var firstAdded = items.FirstOrDefault();
        if (firstAdded != null && output != null && (play || state == "stopped")) StartTrack(firstAdded);
        // The SoundFont engine still loading (e.g. PowerMIDI started with a file): the file plays once it is ready.
        else if (firstAdded != null && output == null && IsSoundFontEngine && (play || state == "stopped")) (playWhenReady, playWhenReadyFrom) = (firstAdded, 0);
    }

    // From this number of files added at once, they are read in the background.
    const int BackgroundReadFrom = 20;

    // The files the playlist takes: MIDI files, and tracker modules (converted when played, see ModuleConverter).
    static bool IsPlayable(string path) => MidiTools.IsMidiFile(path) || ModuleConverter.IsModule(path);

    // Format, duration and readability of a row (any thread). A module: its format ("XM"), its duration once converted.
    static (string Standard, string Duration, bool Unreadable) ReadInfo(PlaylistItem item) =>
        item.Module == null ? ReadInfo(item.Path)
        : (ModuleConverter.Format(item.Module), SamePath(item.Path, item.Module) ? "" : ReadInfo(item.Path).Duration, false);

    // Format, duration and readability of a file (any thread).
    static (string Standard, string Duration, bool Unreadable) ReadInfo(string path)
    {
        try
        {
            var midi = MidiTools.ReadFile(path);
            return (MidiTools.GetStandard(midi), MidiTools.FormatTime(MidiTools.GetDuration(midi)), false);
        }
        catch { return ("?", "unreadable", true); }
    }

    static void ApplyInfo(PlaylistItem item, (string Standard, string Duration, bool Unreadable) info)
    {
        item.Standard = info.Standard;
        item.Duration = info.Duration;
        item.Unreadable = info.Unreadable;
    }

    // Reads the files by groups on other threads (a few at once), each group shown when read (on the window's thread, the
    // continuation of the await). A row removed meanwhile is filled in for nothing. Until read, a file is not known as
    // unreadable: the playlist going on by itself could reach it (its error then shown), which takes far longer than
    // reading. Once all read, the status line loses its "reading" (reading: the text it had then, done: the one after),
    // unless another message has replaced it meanwhile.
    async void ReadInfoInBackground(List<PlaylistItem> items, string reading, string done)
    {
        foreach (var item in items) item.Duration = "…";
        const int GroupSize = 64;
        for (int start = 0; start < items.Count; start += GroupSize)
        {
            var group = items.Skip(start).Take(GroupSize).ToList();
            var infos = await Task.Run(() => group.AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(ReadInfo).ToList());
            for (int i = 0; i < group.Count; i++) ApplyInfo(group[i], infos[i]);
        }
        if (Status == reading) Status = done;
    }

    // A file opened in the Library tab (a random file too): played (added to the playlist first, unless it is there
    // already), with the Mixer tab shown (the instruments it plays).
    void PlayFromLibrary(string path)
    {
        var item = Playlist.FirstOrDefault(i => SamePath(i.Path, path));
        if (item == null)
        {
            AddFiles(new[] { path });   // plays it if nothing else was in progress
            item = Playlist.LastOrDefault(i => SamePath(i.Path, path));
            if (item == null) return;
        }
        if (!(item == current && state == "playing" && playback?.IsRunning == true)) StartTrack(item);
        SelectedTrack = item;
        SelectedTab = 0;
    }

    void AddFilesFromDialog()
    {
        var files = view.PickMidiFiles(Directory.Exists(lastFolder) ? lastFolder : null);
        if (files == null || files.Count == 0) return;
        lastFolder = Path.GetDirectoryName(files[0]);
        AddFiles(files);
    }

    void AddFolderFromDialog()
    {
        var folder = view.PickFolder(Directory.Exists(lastFolder) ? lastFolder : null);
        if (folder == null) return;
        lastFolder = folder;
        AddFiles(new[] { folder });
    }

    // Moves tracks of the playlist (drag and drop, Ctrl+Up / Ctrl+Down) before the one at target (Count: at the end),
    // in their order, together. The track being played goes on; Next / Previous follow the new order.
    public void MoveTracks(IList selected, int target)
    {
        var moving = (selected?.Cast<PlaylistItem>() ?? Enumerable.Empty<PlaylistItem>()).Where(Playlist.Contains).OrderBy(Playlist.IndexOf).ToList();
        if (moving.Count == 0) return;
        target = Math.Clamp(target, 0, Playlist.Count);
        var order = Playlist.Except(moving).ToList();
        order.InsertRange(Math.Clamp(target - moving.Count(i => Playlist.IndexOf(i) < target), 0, order.Count), moving);
        for (int i = 0; i < order.Count; i++)
        {
            int from = Playlist.IndexOf(order[i]);
            if (from != i) Playlist.Move(from, i);   // moved, not removed: the selection stays
        }
        UpdateNumbers();
    }

    // One row up (-1) or down (+1); nothing at the top / bottom.
    void MoveBy(IList selected, int direction)
    {
        var indexes = (selected?.Cast<PlaylistItem>() ?? Enumerable.Empty<PlaylistItem>()).Select(Playlist.IndexOf).Where(i => i >= 0).ToList();
        if (indexes.Count == 0) return;
        if (direction < 0 && indexes.Min() > 0) MoveTracks(selected, indexes.Min() - 1);
        else if (direction > 0 && indexes.Max() < Playlist.Count - 1) MoveTracks(selected, indexes.Max() + 2);
    }

    void Remove(IList selected)
    {
        if (selected == null) return;
        var items = selected.Cast<PlaylistItem>().ToList();
        // The file of the manual settings is removed: they are saved or discarded now.
        bool leaving = items.Any(i => i.Path == settingsFile);
        if (leaving && !ConfirmLeaveSettings()) return;
        bool trackGone = false;
        foreach (var item in items)
        {
            if (item == current) { StopTrack(); ForgetOtherPorts(); current = null; ResetNowPlaying(); trackGone = true; }
            Playlist.Remove(item);
        }
        if (leaving) ForgetSettingsFile();
        // The track loaded removed (or the file of the settings, with no track loaded): mixer, effects, screen and
        // module as at a start without files.
        if (trackGone || leaving && current == null) ApplyModeWithoutTrack(say: false);
        UpdateNumbers();
    }

    // Returns false if the user chose to stay on the current track (unsaved settings).
    bool ClearPlaylist()
    {
        if (!ConfirmLeaveSettings()) return false;
        // A track loaded (or settings of a file): back to a start without files below; none: that state already, no
        // reset sent again (the window waits for each one).
        bool loaded = current != null || settingsFile != null;
        StopTrack();
        ForgetOtherPorts();
        current = null;
        Playlist.Clear();
        ResetNowPlaying();
        ForgetSettingsFile();
        if (loaded) ApplyModeWithoutTrack(say: false);   // mixer, effects, screen and module as at a start without files
        Status = "Playlist cleared.";
        return true;
    }

    // Files opened from outside while PowerMIDI runs (a MIDI file opened in Explorer, the command line): they
    // replace the playlist, and the first one plays. Nothing playable among them: the playlist is left as it is.
    public void OpenFiles(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (!list.Any(p => Directory.Exists(p) || IsPlayable(p))) return;
        if (Playlist.Count > 0 && !ClearPlaylist()) return;
        AddFiles(list, play: true);
    }

    // The manual settings no longer have a file (removed from the playlist): cleared, mode back to Auto,
    // so that the next track starts clean, without asking again. With no track left, the callers (Remove, Clear) then
    // bring the mixer, effects and module back to a start without files (ApplyModeWithoutTrack: one reset).
    void ForgetSettingsFile()
    {
        if (settingsFile == null) return;
        ClearManualSettings();
        savedSignature = "";
        ResetSpeedAndPitch();
        lastSavedTarget = null;
        settingsFile = null;
        Mixer.Refresh();
        Effects.Refresh();
    }

    // ---------- Now playing ----------

    string title = "No track";
    public string Title { get => title; private set => Set(ref title, value); }

    // Tooltip of the title: file name, copyright and texts of the file.
    string titleToolTip;
    public string TitleToolTip { get => titleToolTip; private set => Set(ref titleToolTip, value); }

    // Standard of the current track ("—" if none); the badge color follows it.
    string currentStandard = "—";
    public string CurrentStandard { get => currentStandard; private set => Set(ref currentStandard, value); }

    // Screen of the module, in the player: the text the file writes on it (MT-32, Sound Canvas, MU; null until the file
    // sends one) and its dot picture (below); otherwise the lyrics of a karaoke file (see UpdateLyrics). Shown when there
    // is some, unless hidden with the display button.
    string displayText;
    public string DisplayText { get => displayText; private set { if (Set(ref displayText, value)) { NotifyDisplay(); ShowText(); } } }
    bool showDisplay = true;
    public bool ShowDisplay { get => showDisplay; set { if (Set(ref showDisplay, value)) NotifyDisplay(); } }
    public bool HasDisplayDots => ModuleDisplay.HasDots;
    // The file has sent a text or a picture, or has lyrics: the screen is shown, unless hidden with the display button.
    public bool HasDisplay => displayText != null || HasDisplayDots || lyrics != null;

    // Text of the screen in two parts: the lyrics already sung (highlighted) and the rest; the file's text in the rest.
    string displaySung = "", displayComing = "";
    public string DisplaySung { get => displaySung; private set => Set(ref displaySung, value); }
    public string DisplayComing { get => displayComing; private set => Set(ref displayComing, value); }

    // Lyrics of the current track (KaraokeLyrics; null: none): the line being sung, with what is sung so far, on two lines
    // when longer than the screen. Updated with the LEDs (30 ms); the text the file writes on the screen comes first.
    KaraokeLyrics lyrics;
    (string Sung, string Coming) lyricsShown = ("", "");

    void SetLyrics(KaraokeLyrics value)
    {
        lyrics = value;
        lyricsShown = value?.At(0, ModuleDisplay.Width) ?? ("", "");
        NotifyDisplay();
        ShowText();
    }

    void UpdateLyrics()
    {
        if (lyrics == null || playback == null || tempoMap == null) return;
        var now = lyrics.At(CurrentTick(), ModuleDisplay.Width);
        if (now == lyricsShown) return;
        lyricsShown = now;
        ShowText();
    }

    void ShowText()
    {
        if (displayText != null || lyrics == null) (DisplaySung, DisplayComing) = ("", displayText ?? "");
        else (DisplaySung, DisplayComing) = lyricsShown;
    }
    public bool DisplayShown => showDisplay && HasDisplay;
    // Display button: pressed while the screen is shown (released while the file has sent nothing, and then inactive).
    public bool DisplayButton { get => DisplayShown; set { if (HasDisplay) ShowDisplay = value; OnPropertyChanged(); } }

    void NotifyDisplay()
    {
        OnPropertyChanged(nameof(HasDisplayDots));
        OnPropertyChanged(nameof(HasDisplay));
        OnPropertyChanged(nameof(DisplayShown));
        OnPropertyChanged(nameof(DisplayButton));
    }

    // Dot picture the file draws on the screen of the module (Sound Canvas, MU: 16 × 16), lit dots in the color of the
    // LCD text, the others in the one of the unlit dots (LcdTextBrush, LcdDotBrush of the theme; all unlit until the file
    // sends one). Drawn in its colors, shown without smoothing: sharp dots. Updated with the LEDs (30 ms), fast enough
    // for an animation, and when the theme changes.
    System.Windows.Media.Imaging.WriteableBitmap displayDots;
    int shownDotsVersion = -1, shownOn = -1, shownOff = -1;
    public System.Windows.Media.ImageSource DisplayDots => displayDots;

    // A color of the theme as 0xRRGGBB (the fallback when the theme does not give it).
    static int ThemeRgb(string key, int fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.SolidColorBrush b
            ? (b.Color.R << 16) | (b.Color.G << 8) | b.Color.B : fallback;

    void UpdateDisplayDots()
    {
        int on = ThemeRgb("LcdTextBrush", 0xA8E05F), off = ThemeRgb("LcdDotBrush", 0x2C3A1D);
        int version = ModuleDisplay.DotsVersion;
        if (version == shownDotsVersion && on == shownOn && off == shownOff) return;
        (shownDotsVersion, shownOn, shownOff) = (version, on, off);
        displayDots ??= new System.Windows.Media.Imaging.WriteableBitmap(16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null);
        var dots = ModuleDisplay.Dots();
        var pixels = new int[256];
        for (int i = 0; i < 256; i++) pixels[i] = dots[i] ? on : off;
        displayDots.WritePixels(new System.Windows.Int32Rect(0, 0, 16, 16), pixels, 16 * 4, 0);
        OnPropertyChanged(nameof(DisplayDots));
        NotifyDisplay();
    }

    string timeText = "00:00 / 00:00";
    public string TimeText { get => timeText; private set => Set(ref timeText, value); }

    string durationText = "00:00";
    double duration = 1;
    public double Duration { get => duration; private set => Set(ref duration, value); }

    // Position bar, in seconds. While the user drags it (IsSeeking), only the time is shown;
    // the jump happens when the mouse button is released (EndSeek).
    double position;
    public double Position
    {
        get => position;
        set
        {
            if (!Set(ref position, value) || updatingPosition) return;
            if (IsSeeking) TimeText = $"{MidiTools.FormatTime(TimeSpan.FromSeconds(value))} / {durationText}";
        }
    }

    public bool IsSeeking { get; set; }

    public void EndSeek()
    {
        IsSeeking = false;
        Run(() =>
        {
            // Stopped: the position is kept, Play starts there (see TogglePlayPause).
            if (playback == null) { if (current != null) TimeText = $"{MidiTools.FormatTime(TimeSpan.FromSeconds(position))} / {durationText}"; return; }
            MoveTo(new MetricTimeSpan(TimeSpan.FromSeconds(position)));   // the channels as the file has them there
        });
    }

    void SetPosition(double seconds)
    {
        updatingPosition = true;
        try { Position = seconds; }
        finally { updatingPosition = false; }
    }

    // A track is loaded: the position bar is enabled (disabled on "No track").
    bool hasTrack;
    public bool HasTrack { get => hasTrack; private set => Set(ref hasTrack, value); }

    void ResetNowPlaying()
    {
        HasTrack = false;
        ClearLoop();
        Title = "No track";
        TitleToolTip = null;
        CurrentStandard = "—";
        TimeText = "00:00 / 00:00";
        SetPosition(0);
        eventEditor?.Clear();   // nothing to list
        SetLyrics(null);
    }

    string playGlyph = GlyphPlay;
    public string PlayGlyph { get => playGlyph; private set => Set(ref playGlyph, value); }

    void SetState(string newState)
    {
        state = newState;
        PlaybackPriority.Set(newState == "playing");   // same timing in the background (timer, priority, no sleep)
        PlayGlyph = newState == "playing" ? GlyphPause : GlyphPlay;
        HasTrack = current != null;
    }

    // ---------- Volume, shuffle, repeat ----------

    double masterVolume = 127;
    public double MasterVolume
    {
        get => masterVolume;
        set
        {
            if (!Set(ref masterVolume, value)) return;
            OnPropertyChanged(nameof(MasterVolumeText));
            OnPropertyChanged(nameof(VolumeGlyph));
            Run(() => { if (output != null) ChannelMixer.SetMasterVolume(output, (int)value); });
        }
    }

    public string MasterVolumeText => ((int)masterVolume).ToString();

    // Speaker icon next to the volume: muted at 0 (by its click or the slider), as an integer: the one sent (e.g. 0.4 from the slider).
    public string VolumeGlyph => (int)masterVolume == 0 ? "" : "";

    // Click on the icon: volume to 0, then back to the one before (full when it was already at 0, e.g. at startup).
    double volumeBeforeMute = 127;
    void ToggleMute()
    {
        if ((int)masterVolume > 0) { volumeBeforeMute = masterVolume; MasterVolume = 0; }
        else MasterVolume = (int)volumeBeforeMute > 0 ? volumeBeforeMute : 127;
    }

    bool shuffle;
    public bool Shuffle { get => shuffle; set => Set(ref shuffle, value); }

    // Three-state repeat button: off → track → playlist → off (1: playlist, 2: track).
    int repeatMode;
    public int RepeatMode
    {
        get => repeatMode;
        set
        {
            if (!Set(ref repeatMode, value)) return;
            Run(ApplyLoopMode);   // repeat track: endless loop; otherwise the remaining extra pass
            OnPropertyChanged(nameof(IsRepeatOn));
            OnPropertyChanged(nameof(RepeatGlyph));
            OnPropertyChanged(nameof(RepeatToolTip));
        }
    }

    public bool IsRepeatOn => repeatMode > 0;
    public string RepeatGlyph => repeatMode == 2 ? "" : "";   // 🔂 / 🔁
    public string RepeatToolTip => repeatMode switch
    {
        1 => "Repeat playlist",
        2 => "Repeat track",
        _ => "Repeat: off",
    };

    // ---------- Playback ----------

    // The other MIDI ports of the track, on the SoundFont engine (see CreatePlayback). Stopped with the track, it is kept
    // until another track is played, the track is removed or the port changes: the Mixer still shows their rows (B1-B16),
    // and their settings still act, as those of the first port.
    OtherPortsPlayer otherPorts;
    // The track was last played with its MIDI ports apart (the first one by the playback, the others by otherPorts):
    // its settings are saved port by port (see WriteSettings).
    bool playedOnPorts;

    // The rows of the other ports hidden: no track played on several ports any more (removed, port changed). The Event
    // Editor lists the track again, on 16 channels.
    void ForgetOtherPorts()
    {
        if (otherPorts == null) return;
        otherPorts.Dispose();
        otherPorts = null;
        eventsPending = true;
    }

    void StopTrack()
    {
        ReleaseKeyboardNotes();
        if (playback != null)
        {
            playback.Stop();
            playback.Dispose();
            playback = null;
        }
        otherPorts?.Dispose();   // it no longer follows the playback, its notes cut (kept for the Mixer)
        if (output != null) MidiTools.SendPanic(output);
        SetState("stopped");
    }

    // Pause: the playback stops where it is, and no note keeps sounding (see MidiTools.ReleaseNotes).
    void PausePlayback()
    {
        playback.Stop();
        ReleaseNotes();
        SetState("paused");
    }

    void ReleaseNotes()
    {
        if (output != null) MidiTools.ReleaseNotes(output, ChannelMixer.Sustain, ChannelMixer.Sostenuto);
    }

    // ---------- Files made for the SoundFont engine ----------
    // A module (its samples are in the SoundFont of its conversion), or a MIDI file naming its SoundFont (SF_BANK tag,
    // unless the tag is not read: SoundFonts tab), played on another port: the MIDI OUT switches to the engine, which
    // loads the file's SoundFont, and the file starts once it is ready (playWhenReady). For this session only: the port
    // chosen by hand stays the one remembered (PowerMIDI.ini). A tag whose SoundFont is not found: the port is kept (the
    // file plays there; the missing name in the status line). False: nothing to switch (the engine already, no
    // FluidSynth, another file, a SoundFont not found).
    string switchedFor;   // why the MIDI OUT switched, for the status line of the file's start
    string tagMissing;    // the SoundFont the tag of the file names, not found: the port kept (status line of its start)

    bool SwitchToEngineFor(PlaylistItem item, MidiFile midi, double from)
    {
        tagMissing = null;
        if (IsSoundFontEngine || !SoundFontOutput.IsAvailable) return false;
        string why = null;
        if (item.Module != null) why = $"{ModuleConverter.Format(item.Module)} module";
        else if (SoundFonts.ReadTag && SoundFontFinder.TagValue(midi) != null)
        {
            if (SoundFontFinder.TagPath(item.Path, midi, SoundFonts.Folder, out var missing) != null) why = $"{SoundFontFinder.Tag} tag";
            else tagMissing = missing;
        }
        if (why == null) return false;
        // No port remembered yet (first use, PowerMIDI.ini without one): the port used so far becomes the remembered one,
        // as if chosen by hand. Otherwise the engine would be saved at close, and the next session would start on it.
        savedPort ??= outputName;
        selectedPort = SoundFontOutput.PortName;   // shown in the list, not remembered (not a choice by hand)
        OnPropertyChanged(nameof(SelectedPort));
        OpenPort(SoundFontOutput.PortName, SoundFontFor(item, midi));
        (playWhenReady, playWhenReadyFrom, confirmedPath) = (item, from, item.Path);
        switchedFor = why;
        return true;
    }

    // ---------- Modules (.xm, .mod…) ----------
    // A module is converted by mod2midi (ModuleConverter) outside the interface's thread, then started from the MIDI
    // file of its conversion (the row's path from then on), unless another start or Stop came meanwhile (moduleJob: the
    // number of the last one). The SoundFont engine is checked by StartTrack.
    int moduleJob;

    async void ConvertAndStart(PlaylistItem item, double from)
    {
        int job = ++moduleJob;
        var module = item.Module;
        Status = $"Converting {item.Name} (mod2midi)…";
        try
        {
            item.Path = await Task.Run(() => ModuleConverter.Convert(module, AppContext.BaseDirectory));
            ApplyInfo(item, ReadInfo(item));
        }
        catch (Exception ex)
        {
            if (job == moduleJob) Status = $"{item.Name}: {ex.Message}";
            return;
        }
        if (job != moduleJob || !Playlist.Contains(item)) return;
        Run(() => StartTrack(item, from));
    }

    // from: start position (seconds), when the track is played from a point of the position bar.
    void StartTrack(PlaylistItem item, double from = 0)
    {
        // A module: only with the SoundFont engine (its samples are in the SoundFont of its conversion; a module of sounds
        // would play others), the MIDI OUT switched to it below (SwitchToEngineFor). Not converted yet (or its conversion
        // gone): converted first, then started (ConvertAndStart).
        if (item.Module != null && !IsSoundFontEngine && !SoundFontOutput.IsAvailable) { moduleJob++; Status = $"{item.Name}: module files need SoundFont engine (FluidSynth not found)."; return; }
        if (item.Module != null && (SamePath(item.Path, item.Module) || !File.Exists(item.Path))) { ConvertAndStart(item, from); return; }
        moduleJob++;   // a module being converted for another start is not started when its conversion ends
        // Another file with unsaved settings: ask before losing them (once: not again when it waited for the engine).
        if (settingsFile != null && settingsFile != item.Path && confirmedPath != item.Path && !ConfirmLeaveSettings()) return;
        confirmedPath = null;
        // A SoundFont chosen in the list for another track: this one finds its own (see SoundFontFor).
        if (soundFontChoice is { } choice && !SamePath(choice.Track, item.Path)) soundFontChoice = null;
        // Read first: an unreadable file (its error shown) changes nothing, neither the track being played nor its
        // settings.
        var midi = ReadTrackFile(item.Path);   // with its changes (Event Editor: changes, Record)
        // A file made for the SoundFont engine on another port: the engine first (the track then starts when it is ready).
        if (SwitchToEngineFor(item, midi, from)) return;
        // SF2 mode: its SoundFont loaded first, if it is not the engine's (the track then starts when it is ready).
        if (!EngineReadyFor(item, midi, from)) return;
        StopTrack();
        if (output == null) throw new InvalidOperationException(IsSoundFontEngine ? "SoundFont engine not ready (SoundFont loading or missing)." : "No MIDI port selected.");
        if (mixerAppendTick != null) { mixerAppendTick = null; NotifyInsert(); }   // Append of the Mixer: over (its position is the old playback's)

        // Another file: the manual settings of the previous track (instruments, volume, pan, effects,
        // muted channels, forced mode) are cleared. They are kept if the same track is played again. Also those set while
        // no track was loaded (after a track was removed or the playlist cleared): a file starts with its own values.
        if (settingsFile != item.Path)
        {
            ClearManualSettings();
            savedSignature = "";
            ResetSpeedAndPitch();
            lastSavedTarget = null;
            Mixer.ShownController = ChannelMixer.Volume;   // the sliders of the Mixer tab back to Volume (CC7)
        }
        settingsFile = item.Path;

        var std = selectedMode == "Auto" ? MidiTools.GetStandard(midi) : selectedMode;
        ChannelMixer.ForceMode = isForced;   // file resets ignored
        ChannelMixer.Mt32Mode = std == "MT-32";   // MT-32 reverb SysEx follow the Effects tab
        ChannelMixer.Gm2Mode = std == "GM2";      // GM2 reverb / chorus SysEx too
        ChannelMixer.XgMode = std == "XG";        // XG voice map chosen in the Mixer tab
        ChannelMixer.GsMode = std == "GS";
        ChannelMixer.DropManufacturers = isForced ? MidiTools.GetOtherModeManufacturers(std) : Array.Empty<int>();   // forced: other modes' SysEx ignored

        MidiTools.SendReset(output, std);
        ChannelMixer.ResetChannelState(std == "XG");
        ChannelMixer.SetMasterVolume(output, (int)MasterVolume);
        ShowStandard(std);
        ApplyMixerState();   // same track played again: the chosen instruments are resent

        loopsDone = 0;
        if (current?.Path != item.Path) ForgetTempLoop();   // another track: its own loop only
        var pb = CreatePlayback(midi);
        SetPosition(0);
        TimeText = $"00:00 / {durationText}";
        ShowTrackInfo(midi, item, std);

        current = item;
        if (item.Library is { } key) Library.RecordPlay(key);   // a file of the Library tab: its plays are counted
        if (from > 0)
        {
            var at = TimeSpan.FromSeconds(from);
            PlaceInLoop(TimeConverter.ConvertFrom(new MetricTimeSpan(at), tempoMap));
            pb.MoveToTime(new MetricTimeSpan(at));
            ChaseState(CurrentTick());   // the channels as the file has them there
            SetPosition(from);
            TimeText = $"{MidiTools.FormatTime(at)} / {durationText}";
        }
        pb.Start();
        SetState("playing");
        SelectedTrack = item;
        UpdateNumbers();
        // Status line: only what is worth knowing (the port and the mode are shown elsewhere): the loop of the track, where
        // a file of the Library tab is, the sounds the file changes by SysEx (MT-32 timbres, XG / GS drum kits and part
        // tones: see IsCustomSoundSysEx) and the .syx file sent with it.
        var parts = new List<string>();
        if (switchedFor != null) { parts.Add($"MIDI OUT switched to SoundFont engine ({switchedFor})"); switchedFor = null; }
        if (tagMissing != null) { parts.Add($"{SoundFontFinder.Tag} file not found: {tagMissing} (MIDI OUT kept)"); tagMissing = null; }
        if (LoopStatus is { } loopText) parts.Add(loopText);
        bool custom = midi.GetTrackChunks().SelectMany(c => c.Events).OfType<SysExEvent>().Any(e => MidiTools.IsCustomSoundSysEx(e.Data, std));
        var syxName = MidiTools.AddedSyxFile(item.Path) is { } syx ? Path.GetFileName(syx) : null;
        if (custom) parts.Add(syxName != null ? $"Custom SysEx patches detected ({syxName})" : "Custom SysEx patches detected");
        else if (syxName != null) parts.Add($"SysEx from {syxName}");
        if (item.Library is { } libraryKey) parts.Add(Library.ShownPath(libraryKey));
        if (item.Module is { } module) parts.Add($"Converted from {ModuleConverter.Format(module)} by mod2midi");
        // A file on several MIDI ports: their channels with the SoundFont engine, merged on a module.
        if (MidiPorts.HasOtherPorts(midi))
        {
            int last = Math.Min(midi.GetTrackChunks().Max(MidiPorts.PortsOf(midi)), SoundFontOutput.Channels / 16 - 1);
            var ports = last == 1 ? "Port B" : $"Ports B-{(char)('A' + last)}";
            parts.Add(otherPorts != null ? $"{ports} on SoundFont channels 17-{16 * (last + 1)}" + (last > 1 ? " (Mixer: port B only)" : "")
                                         : "File on several MIDI ports: merged on 16 channels");
        }
        Status = string.Join(" — ", parts);
    }

    // "Now playing": title of the file (name of its first track), otherwise the file name; tooltip; standard.
    void ShowTrackInfo(MidiFile midi, PlaylistItem item, string std)
    {
        var (fileTitle, copyright, texts) = MidiTools.GetInfo(midi);
        Title = fileTitle ?? item.Name;
        var tip = new List<string> { $"File: {item.Name}" };
        if (copyright != null) tip.Add($"Copyright: {copyright}");
        tip.AddRange(texts);
        TitleToolTip = string.Join("\n", tip);
        CurrentStandard = std;
    }

    volatile Exception playbackError;   // set by the playback thread, read by the timer

    // Playback of a track (with its changes) on the output, its tempo map and duration.
    // A file on several MIDI ports (MidiPorts) with the SoundFont engine: the playback (and the Mixer) has the first
    // port; the tracks of the other ports are played on the engine's channels above 16 by OtherPortsPlayer, which
    // follows it.
    Playback CreatePlayback(MidiFile midi)
    {
        ForgetOtherPorts();
        IReadOnlyList<PortEvent> others = null;
        Dictionary<int, PortPassages> portPassages = null;
        playedOnPorts = output is SoundFontOutput && MidiPorts.HasOtherPorts(midi);
        if (playedOnPorts)
        {
            // The passages of the instruments and controllers of each other port (see PortInstruments, PortControllers),
            // from the tracks of that port.
            var file = midi;
            bool followResets = !ChannelMixer.ForceMode;
            var portOf = MidiPorts.PortsOf(midi);
            portPassages = midi.GetTrackChunks().Select(portOf).Where(p => p > 0).Distinct()
                .ToDictionary(p => p, p => new PortPassages(InstrumentPassages.Read(file, followResets, chunk => portOf(chunk) == p),
                                                            ControllerPassages.Read(file, followResets, chunk => portOf(chunk) == p)));
            (midi, others) = MidiPorts.Split(midi);
        }
        var pb = midi.GetPlayback(output);
        playedFile = midi;
        ChannelMixer.Passages = InstrumentPassages.Read(midi, !ChannelMixer.ForceMode);   // the instruments chosen per passage
        ChannelMixer.CcPassages = ControllerPassages.Read(midi, !ChannelMixer.ForceMode);   // the fixed controllers' first passages
        SetLyrics(KaraokeLyrics.Read(midi));   // a karaoke file: its lyrics on the screen
        pb.InterruptNotesOnStop = true;
        // Every Note On and Note Off of the file is played, as the file has them. By default the playback library keeps
        // one active note per key: it drops the Note On of a key already held, and the Note Off of a key it does not
        // hold. Both are needed: a note started again on a held key (two Note On, two Note Off, e.g. sttng.mid at
        // 0:29) keeps one voice per Note On in the module; a note whose Note Off was skipped at a loop end (see
        // MainViewModel.Loop.cs) stays active for the library, which would not play it again.
        pb.SendNoteOnEventsForActiveNotes = true;
        pb.SendNoteOffEventsForNonActiveNotes = true;
        // A jump (position bar, loop, a start from a position) does not start again the notes held across the new
        // position: by default the playback library sends their Note On there, so that every channel with a note in
        // progress plays at once (e.g. a module converted by mod2midi: each channel holds its note until the next one, 12
        // channels at once in CONGON~1.mid at 1:00). The notes held at the old position still get their Note Off when the
        // playback stops for the jump (InterruptNotesOnStop; measured: DryWetMIDI 8.0.3).
        pb.TrackNotes = false;
        // After a seek, the pitch bend is sent again by the playback library; the programs and controllers by ChaseState
        // (MainViewModel.Seek.cs), through the mixer: sent by the library on the next start, they would bypass it (the
        // settings in blue replaced by the file's values).
        pb.TrackProgram = false;
        pb.TrackControlValue = false;
        pb.TrackPitchValue = true;
        // Passes each event through the mixer (fixed values, LEDs); while looping, the events starting at the loop end
        // are skipped (see MainViewModel.Loop.cs).
        pb.EventCallback = (e, raw, time) => IsLoopSeam(raw) ? null : ChannelMixer.Callback(e, raw, time);
        pb.NoteCallback = (note, raw, length, time) => IsLoopSeam(raw) ? null : TransposeNote(ChannelMixer.NoteCallback(note, raw, length, time));
        pb.Speed = speed / 100;   // speed and pitch sliders (MainViewModel.Speed.cs)
        // An error while playing (a damaged event, the port lost) stops the playback library: said by the timer (OnTimer),
        // instead of being taken for the end of the track.
        // Only the error of the playback in progress (one replaced since may still report one while it closes).
        playbackError = null;
        pb.ErrorOccurred += (_, e) => { if (playback == pb) playbackError = e.Exception; };
        playback = pb;
        // The other ports: their player follows this playback while it is the current one (created after it is: its
        // first look would otherwise find another playback, and end).
        if (others is { Count: > 0 } && output is SoundFontOutput engine)
            otherPorts = new OtherPortsPlayer(others, midi.GetTempoMap(),
                () => playback != pb ? null : (pb.IsRunning, (long)pb.GetCurrentTime<MidiTimeSpan>().TimeSpan, pb.Speed),
                (e, port) => engine.SendEvent(e, port), () => transposeSemitones, portPassages, () => engine.Resets)
                { IsKitProgram = defs.IsSoundFontKit };
        tempoMap = midi.GetTempoMap();
        eventsPending = true;   // the Event Editor lists it at the next timer tick (after the start)
        TimeSpan length = pb.GetDuration<MetricTimeSpan>();
        durationText = MidiTools.FormatTime(length);
        Duration = Math.Max(1, length.TotalSeconds);
        SetUpLoop(midi, pb);   // video game loop (MainViewModel.Loop.cs)
        return pb;
    }

    // Clears the manual settings (mixer, forced mode, effects) without sending anything to the module
    // (a reset follows at the start of the track). Returns true if there were any.
    // edits: the changes of the Event Editor too.
    bool ClearManualSettings(bool edits = true)
    {
        bool had = Mixer.ClearManualSettings();
        if (isForced)
        {
            // Back to the mode detected in the file.
            SetModeQuietly("Auto");
            ChannelMixer.ForceMode = false;
            ChannelMixer.DropManufacturers = Array.Empty<int>();
            had = true;
        }
        had |= Effects.ClearManualSettings();
        if (edits) had |= ClearEdits();   // Event Editor
        return had;
    }

    // auto: the playlist goes on by itself (end of a track): the files that could not be read are skipped.
    void MoveTrack(int direction, bool auto = false)
    {
        int count = Playlist.Count;
        if (count == 0) return;
        int index = current != null ? Playlist.IndexOf(current) : -1;
        bool Playable(int i) => !auto || !Playlist[i].Unreadable;
        int next;
        if (shuffle && count > 1)
        {
            var choices = Enumerable.Range(0, count).Where(i => i != index && Playable(i)).ToList();
            if (choices.Count == 0) { EndOfPlaylist(); return; }
            next = choices[random.Next(choices.Count)];
        }
        else
        {
            next = index;
            for (int tries = 0; ; tries++)
            {
                next += direction;
                if (next >= count)
                {
                    if (repeatMode >= 1) next = 0;
                    else { EndOfPlaylist(); return; }
                }
                if (next < 0) next = 0;
                if (Playable(next)) break;
                if (tries >= count) { EndOfPlaylist(); return; }   // none readable
            }
        }
        StartTrack(Playlist[next]);
    }

    void EndOfPlaylist()
    {
        StopTrack();
        UpdateNumbers();
        Status = "End of playlist.";
    }

    void TogglePlayPause()
    {
        switch (state)
        {
            case "playing": PausePlayback(); break;
            case "paused": playback.Start(); SetState("playing"); break;
            default:
                // Stopped: the current track from the position chosen on the bar (the start once at its end).
                var item = SelectedTrack ?? current ?? Playlist.FirstOrDefault();
                if (item != null) StartTrack(item, item == current && position < Duration - 0.5 ? position : 0);
                break;
        }
        UpdateNumbers();
    }

    void Stop()
    {
        moduleJob++;   // a module being converted is not started when its conversion ends
        StopTrack();
        if (current != null) { SetPosition(0); TimeText = $"00:00 / {durationText}"; }
        UpdateNumbers();
    }

    // Like most players: after 3 s, "previous" goes back to the start of the track.
    void Previous()
    {
        if (playback != null && ((TimeSpan)playback.GetCurrentTime<MetricTimeSpan>()).TotalSeconds > 3)
        {
            MoveTo(new MidiTimeSpan(0));   // not MoveToStart: with a loop, that would be the loop start
        }
        else MoveTrack(-1);
    }

    // Main timer (200 ms): mixer and effects display, position, end of track.
    void OnTimer()
    {
        if (prompting) return;   // confirmation prompt open: do not move on
        Mixer.Refresh();
        CheckKeyboardPort();
        Effects.Refresh();
        if (output is SoundFontOutput engine)   // SoundFonts tab
        {
            SoundFonts.DelayText = $"~{engine.Delay:0} ms";
            ShowVoices();
        }
        DisplayText = ModuleDisplay.Text;
        LoadEvents();
        RefreshEventsFixed();
        if (playback == null || state != "playing") return;
        UpdateLoop();
        if (playbackError is { } error)   // stopped by an error: the playlist does not go on (nor the track again, with repeat)
        {
            // Said first: stopping sends to the port, which fails if the error was the port lost.
            playbackError = null;
            Status = $"Playback stopped: {error.Message}";
            StopTrack();
            UpdateNumbers();
            return;
        }
        if (!playback.IsRunning)   // end of track
        {
            if (repeatMode == 2) StartTrack(current); else MoveTrack(1, auto: true);
            return;
        }
        if (IsSeeking) return;
        TimeSpan now = playback.GetCurrentTime<MetricTimeSpan>();
        SetPosition(now.TotalSeconds);   // also every 30 ms (UpdatePositionBar)
        TimeText = $"{MidiTools.FormatTime(now)} / {durationText}";
        eventEditor?.UpdatePosition(now.TotalSeconds);
    }

    // Sliders of the Mixer while playing, with the LEDs (30 ms), as the position bar.
    void UpdateMixerSliders()
    {
        if (playback == null || state != "playing" || prompting) return;
        Mixer.RefreshSliders();
    }

    // Position bar while playing, with the LEDs (30 ms) so that it moves smoothly; not while the user drags it.
    void UpdatePositionBar()
    {
        if (playback == null || state != "playing" || IsSeeking || prompting || !playback.IsRunning) return;
        SetPosition(((TimeSpan)playback.GetCurrentTime<MetricTimeSpan>()).TotalSeconds);
    }
}
