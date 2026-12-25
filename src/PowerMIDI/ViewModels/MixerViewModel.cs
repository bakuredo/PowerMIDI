using Melanchall.DryWetMidi.Multimedia;
using PowerMIDI.Behaviors;
using PowerMIDI.Core;

namespace PowerMIDI.ViewModels;

// Mixer tab: 16 channels with LED, GS map, instrument, slider of the chosen controller, value and mute.
// The state itself lives in ChannelMixer (shared with the playback thread); this view model shows it and
// turns the user's actions into ChannelMixer calls.
public sealed class MixerViewModel : ObservableObject
{
    // Controllers shown by the sliders (ChannelMixer index; the "Sliders" menu gives it in the Tag of each item):
    // 0 = Volume (CC7), 1 = Pan (CC10), 2 = Reverb (CC91), 3 = Chorus (CC93), 4 = Variation / Delay (CC94),
    // 5 = Attack (CC73), 6 = Decay (CC75), 7 = Release (CC72), 8 = Cutoff (CC74), 9 = Resonance (CC71),
    // 10 = Vibrato Rate (CC76), 11 = Vibrato Depth (CC77), 12 = Vibrato Delay (CC78), 13 = Modulation (CC1, first in the menu),
    // 14 = Expression (CC11, after Volume in the menu), 15 = Portamento Time (CC5, last in the menu).
    public static readonly string[] ControllerNames = { "Volume", "Pan", "Reverb", "Chorus", "Variation / Delay", "Attack Time",
        "Decay Time", "Release Time", "Filter Cutoff", "Filter Resonance", "Vibrato Rate", "Vibrato Depth", "Vibrato Delay", "Modulation", "Expression", "Portamento Time" };
    public static int ControllerCount => ControllerNames.Length;

    public static readonly MapChoice[] GsMapChoices = { new("8850", 4), new("Pro", 3), new("88", 2), new("55", 1) };
    // GS default map chosen in the Mixer (the module played as an SC-88Pro, an SC-88…): only the maps that module
    // has, its own and the older ones. Auto: all of them (SC-8850).
    static int NewestGsMap => ChannelMixer.GsDefaultMapOverride >= 1 ? ChannelMixer.GsDefaultMapOverride : InstrumentDefinitions.DefaultGsMap;
    static readonly MapChoice[][] gsMapChoicesUpTo = Enumerable.Range(0, 5).Select(n => GsMapChoices.Where(m => m.Map <= n).ToArray()).ToArray();
    static MapChoice[] GsMapChoicesUpTo(int map) => gsMapChoicesUpTo[map];
    public static readonly MapChoice[] XgMapChoices = { new("2000", 2), new("MEX", 3), new("SFX", 4), new("SPL", 5), new("GM2", 6), new("VL", 8), new("SG", 9) };
    // With the MU Basic voice map: what the MU50 has.
    public static readonly MapChoice[] XgMapChoicesMu50 = { new("50", InstrumentDefinitions.XgMu50Map), new("SFX", 4) };

    static readonly long LedHoldTicks = TimeSpan.FromMilliseconds(100).Ticks;

    readonly InstrumentDefinitions defs;
    readonly Func<IOutputDevice> output;   // current MIDI port (null if none)
    readonly Action<string> setStatus;
    readonly Action<Exception> showError;

    public MixerViewModel(InstrumentDefinitions defs, Func<IOutputDevice> output, Action<string> setStatus, Action<Exception> showError)
    {
        this.defs = defs;
        this.output = output;
        this.setStatus = setStatus;
        this.showError = showError;
        Channels = Enumerable.Range(0, 16).Select(c => new ChannelViewModel(this, c)).ToList();
        OtherChannels = Enumerable.Range(0, 16).Select(c => new ChannelViewModel(this, c, 1) { IsVisible = false }).ToList();
        Rows = Channels.Concat(OtherChannels).ToList();
        ResetCommand = new RelayCommand(() => Run(Reset));
    }

    // ---------- Other MIDI port (a file on several ports, with the SoundFont engine) ----------
    // The rows of port B (channels 17-32 of the engine) under those of port A, while such a file plays: each channel as
    // the file plays it (OtherPortsPlayer: instrument, value of the controller shown, activity). Their instrument (chosen
    // per passage, see PortInstruments), slider (fixed values, see PortControllers), mute, solo and keyboard mode act as on
    // port A; not their map (GS and XG only).
    public IReadOnlyList<ChannelViewModel> OtherChannels { get; }
    public IReadOnlyList<ChannelViewModel> Rows { get; }   // the rows of the tab: port A, then port B
    public Func<OtherPortsPlayer> OtherPorts { get; set; }

    bool showsOtherPorts;
    public bool ShowsOtherPorts
    {
        get => showsOtherPorts;
        private set
        {
            if (!Set(ref showsOtherPorts, value)) return;
            foreach (var row in Rows) row.NumberChanged();   // "A1".."B16", or "1".."16"
            foreach (var row in OtherChannels) row.IsVisible = value;
            UpdateSolo();   // the solo counts the rows of port B while shown
        }
    }

    // Instruments (every 200 ms, with Refresh) and sliders of the rows of port B. An instrument list open is left as it is
    // (shown again once closed).
    internal void RefreshOtherPorts()
    {
        var player = OtherPorts?.Invoke();
        ShowsOtherPorts = player != null;
        if (player == null) return;
        foreach (var ch in OtherChannels)
        {
            int c = ch.Channel, port = ch.Port;
            if (player.IsMuted(port, c) != ch.IsMuted) player.SetMuted(port, c, ch.IsMuted);   // the row's mute, on a new track too
            if (ch.IsListOpen) continue;
            if (ch.ListShown) { ch.ListShown = false; ch.InstrumentKey = ""; }   // list closed since it was last opened
            bool used = player.IsUsed(port, c);
            long passage = player.Passage(port, c);
            var choice = PortInstruments.Of(port, c, passage);
            int others = PortInstruments.OtherPassages(port, c, passage);
            bool drum = IsOtherDrumChannel(port, c);
            var part = PortRhythm.Of(port, c);   // drum part chosen (GS drum part)
            var key = $"{used}/{player.Program(port, c)}/{player.BankMsb(port, c)}/{player.BankLsb(port, c)}/{choice}/{others}/{drum}/{part}";
            if (key == ch.InstrumentKey) continue;
            ch.InstrumentKey = key;
            var fileInfo = FileOtherInstrument(port, c);
            var info = CurrentOtherInstrument(port, c);
            var partText = part is int p ? (p > 0 ? " · drum kit" : " · normal part") : "";
            var (state, tooltip) = !used ? (InstrumentState.Unused, "Channel unused so far")
                                 : choice != null ? (InstrumentState.Manual, $"{info.Detail}{partText} (file: {ShownName(fileInfo)})\nChosen for this passage (until next Program Change of file)")
                                 : part != null ? (InstrumentState.Manual, $"{info.Detail}{partText} (file: {ShownName(fileInfo)})")
                                 : (InstrumentState.File, info.Detail);
            if (others > 0) tooltip += $"\nInstrument changed in {others} other passage{(others > 1 ? "s" : "")}";
            var display = new InstrumentChoice { Text = !used ? "—" : ShownName(info), IsDisplay = true };
            Update(ch, () =>
            {
                ch.IsDrum = info.Drum;   // a kit (not an instrument of bank 128 on a drum channel)
                ch.InstrumentItems = new[] { display };
                ch.SelectedInstrument = display;
                ch.InstrumentState = state;
                ch.IsInstrumentMissing = used && info.Missing;
                ch.InstrumentToolTip = tooltip;
                ch.MapEnabled = false;
                ch.SelectedMap = null;
                ch.MapToolTip = "Maps: GS and XG only";
            });
        }
        RefreshOtherSliders();
    }

    // Sound a channel of another port plays: the instrument chosen for its passage, or the file's.
    (int Msb, int Lsb, int Program) CurrentOtherSound(int port, int c)
    {
        var player = OtherPorts?.Invoke();
        if (player == null) return (0, 0, 0);
        return PortInstruments.Of(port, c, player.Passage(port, c)) ?? (player.BankMsb(port, c), player.BankLsb(port, c), player.Program(port, c));
    }

    // Does a channel of another port play drums? Its 10th channel, and those a GS Use for Rhythm Part (the file's, or one
    // chosen, see PortRhythm) has made drum parts; in an XG or GM2 track, by the bank: the file's, or that of the
    // instrument chosen for the passage (see OtherPortsPlayer.IsDrum, InstrumentDefinitions.SoundFontBankDrum).
    public bool IsOtherDrumChannel(int port, int c)
    {
        if (OtherPorts?.Invoke() is not { } player) return c == 9;
        if (PortInstruments.Of(port, c, player.Passage(port, c)) is { } choice && InstrumentDefinitions.SoundFontBankDrum(c, choice.Msb) is bool drum) return drum;
        return player.IsDrum(port, c);
    }

    // Does a channel of another port play a drum kit (a drum channel, not playing an instrument of bank 128: see
    // InstrumentDefinitions.IsSoundFontKit)? For the keyboard mode.
    public bool IsOtherKit(int port, int c) => IsOtherDrumChannel(port, c) && defs.IsSoundFontKit(CurrentOtherSound(port, c).Program);

    // Instrument of a sound on a channel of another port (the SoundFont's preset; a kit on a drum channel).
    InstrumentInfo OtherSound(int port, int c, (int Msb, int Lsb, int Program) sound) =>
        defs.Resolve(InstrumentDefinitions.Sf2Standard, c, sound.Program, sound.Msb, sound.Lsb, IsOtherDrumChannel(port, c) ? 1 : 0);

    InstrumentInfo CurrentOtherInstrument(int port, int c) => OtherSound(port, c, CurrentOtherSound(port, c));

    // The file's instrument of a channel of another port (the choice of the Mixer aside).
    InstrumentInfo FileOtherInstrument(int port, int c)
    {
        var player = OtherPorts?.Invoke();
        return OtherSound(port, c, player == null ? (0, 0, 0) : (player.BankMsb(port, c), player.BankLsb(port, c), player.Program(port, c)));
    }

    // Name of the instrument of a channel of another port (keyboard mode).
    public string OtherInstrumentName(int port, int c) => ShownName(CurrentOtherInstrument(port, c));

    // Sounds offered for a channel of another port (the SoundFont's presets; kits on a drum channel) and the place of
    // the one it plays (-1 if missing), as GetChannelChoices.
    (IReadOnlyList<InstrumentChoice> Choices, int Index, int Program) GetOtherChoices(int port, int c)
    {
        bool drum = IsOtherDrumChannel(port, c);
        var (msb, _, program) = CurrentOtherSound(port, c);
        var choices = defs.GetChoices(InstrumentDefinitions.Sf2Standard, drum, 0);
        msb = defs.SoundFontBank(msb, program);   // bank 0 when the SoundFont does not have the one asked for
        int index = -1;
        for (int i = 0; i < choices.Count; i++)
            if (choices[i].Program == program && (drum || choices[i].Msb == msb)) { index = i; break; }
        return (choices, index, program);
    }

    // Opening the list of a row of port B: back to the file's instrument (in this passage; in all of them, when other
    // passages have an instrument chosen), the normal part or the drum kits (as the rows of port A, see
    // OpenInstrumentList), then the presets of the SoundFont, the current one selected.
    internal void OpenOtherInstrumentList(ChannelViewModel ch)
    {
        var player = OtherPorts?.Invoke();
        if (player == null) return;
        var (choices, index, _) = GetOtherChoices(ch.Port, ch.Channel);
        var items = new List<InstrumentChoice> { new() { Text = $"↺ File instrument ({ShownName(FileOtherInstrument(ch.Port, ch.Channel))})", IsReset = true } };
        int others = PortInstruments.OtherPassages(ch.Port, ch.Channel, player.Passage(ch.Port, ch.Channel));
        if (others > 0)
            items.Add(new InstrumentChoice { Text = $"↺ File instrument passage ({others} other{(others > 1 ? "s" : "")} changed)", IsReset = true, AllPassages = true });
        bool drum = IsOtherDrumChannel(ch.Port, ch.Channel);
        if (BankKinds is { } kinds)   // XG, GM2: by the bank
            foreach (var (bank, text) in kinds)
                items.Add(new InstrumentChoice { Text = text + (drum == IsKitBank(bank) ? "  ✓" : ""), AssignXgBank = bank });
        else   // the GS drum part
            foreach (var (part, text) in Sf2Parts)
                items.Add(new InstrumentChoice { Text = text + (drum == part > 0 ? "  ✓" : ""), AssignPart = part });
        items.AddRange(choices);
        Update(ch, () =>
        {
            ch.AllItems = items;
            ch.SearchText = "";
            ch.InstrumentItems = items;
            ch.SelectedInstrument = index >= 0 ? choices[index] : null;
        });
        ch.ListShown = true;
    }

    // An item of the list of a row of port B chosen: a preset for the passage being played, or the file's instrument.
    internal void SelectOtherInstrument(ChannelViewModel ch, InstrumentChoice item)
    {
        var player = OtherPorts?.Invoke();
        if (item == null || item.IsDisplay || player == null) return;
        if (item.IsReset)
        {
            // Back to the file: its instrument (in this passage, or in all of them) and its drum part.
            player.ClearInstrument(ch.Port, ch.Channel, item.AllPassages);
            if (PortRhythm.Of(ch.Port, ch.Channel) != null) player.ClearRhythm(ch.Port, ch.Channel);
            setStatus(item.AllPassages ? $"Channel {ch.Name}: file instruments in all passages" : $"Channel {ch.Name}: file instrument");
        }
        else if (item.AssignXgBank is int bank) SelectOtherBankKind(ch, player, bank);
        else if (item.AssignPart is int part) SelectOtherPart(ch, player, part);
        else
        {
            // XG or GM2 track: the bank that keeps the kind of the channel (see SoundFontChoiceMsb).
            int msb = SoundFontChoiceMsb(ch.Channel, item.Msb, IsOtherDrumChannel(ch.Port, ch.Channel), player.BankMsb(ch.Port, ch.Channel));
            player.ChooseInstrument(ch.Port, ch.Channel, msb, item.Lsb, item.Program);
            setStatus($"Channel {ch.Name}: MSB {msb} / LSB {item.Lsb} / PC {item.Program + 1}");
        }
        ch.InstrumentKey = "";   // refresh the name (now, or when the list closes)
        if (!ch.IsListOpen) RefreshOtherPorts();
    }

    // Wheel on the closed list of a row of port B: next / previous preset (with Ctrl: next / previous program).
    internal void StepOtherInstrument(ChannelViewModel ch, WheelStep step)
    {
        if (OtherPorts?.Invoke() == null) return;
        var (choices, index, program) = GetOtherChoices(ch.Port, ch.Channel);
        if (StepTarget(choices, index, program, step.Direction, step.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control)) is { } target)
            SelectOtherInstrument(ch, target);
    }

    // Sliders of the rows of port B (every 30 ms while playing, as those of port A): the value of the controller shown,
    // fixed (see PortControllers) or the file's, as RefreshController.
    void RefreshOtherSliders()
    {
        var player = OtherPorts?.Invoke();
        if (player == null) return;
        foreach (var ch in OtherChannels) RefreshOtherSlider(ch, player);
    }

    void RefreshOtherSlider(ChannelViewModel ch, OtherPortsPlayer player)
    {
        int k = shownController, c = ch.Channel, port = ch.Port;
        int value = player.Value(port, c, k), fileValue = player.FileValue(port, c, k);
        var fixedSetting = PortControllers.Of(port, c, k);
        bool isFixed = player.IsFixedActive(port, c, k), hasFixed = fixedSetting != null, wholeTrack = fixedSetting?.WholeTrack == true;
        int fixedValue = fixedSetting?.Value ?? 0;
        int position = ToSlider(k, value);
        var key = $"{k}/{value}/{isFixed}/{hasFixed}/{wholeTrack}/{fixedValue}/{fileValue}";
        if (key == ch.ShownKey && (int)Math.Round(ch.Value) == position) return;
        ch.ShownKey = key;
        var text = FormatShownValue(k, value);
        var fixedText = FormatShownValue(k, fixedValue);
        var name = ControllerNames[k];
        var scope = wholeTrack ? "for whole track" : "until first change";
        Update(ch, () =>
        {
            ch.Value = position;
            ch.ValueText = text;
            ch.IsFixed = isFixed;
            ch.IsWholeTrack = isFixed && wholeTrack;
            ch.SliderToolTip = isFixed ? $"{name} fixed at {text} {scope} (file: {FormatShownValue(k, fileValue)})"
                             : hasFixed ? $"{name} from file: {text} (fixed at {fixedText} until first change, passed)"
                             : $"{name} from file: {text}";
            if (k == ChannelMixer.PortamentoTime)
                ch.SliderToolTip += isFixed ? $"\nPortamento {(value > 0 ? "on" : "off")} (CC65)" : "\nMoving slider turns portamento on (CC65), 0 turns it off";
            ch.ValueToolTip = hasFixed ? $"Fixed {scope}. Right click: {(wholeTrack ? "until first change" : "for whole track")}" : null;
        });
    }

    // Slider of a row of port B moved: the value of the displayed controller fixed, as on port A (SetController).
    internal void SetOtherController(ChannelViewModel ch, int position)
    {
        if (OtherPorts?.Invoke() is not { } player) return;
        player.SetController(ch.Port, ch.Channel, shownController, FromSlider(shownController, position));
        RefreshOtherSlider(ch, player);
    }

    // Right click on the slider of a row of port B: back to the file's value.
    internal void ClearOtherController(ChannelViewModel ch)
    {
        if (OtherPorts?.Invoke() is not { } player) return;
        player.ClearController(ch.Port, ch.Channel, shownController);
        RefreshOtherSlider(ch, player);
    }

    // Right click on the value of a row of port B: fixed for the whole track, or until the first change again.
    internal void ToggleOtherWholeTrack(ChannelViewModel ch)
    {
        if (OtherPorts?.Invoke() is not { } player || PortControllers.Of(ch.Port, ch.Channel, shownController) is not { } f) return;
        player.SetWholeTrack(ch.Port, ch.Channel, shownController, !f.WholeTrack);
        RefreshOtherSlider(ch, player);
    }

    // Mute of a row of port B: the player sets the volume of the channel to 0.
    internal void SetOtherPortMute(ChannelViewModel ch, bool muted)
    {
        Update(ch, () => ch.IsMuted = muted);
        OtherPorts?.Invoke()?.SetMuted(ch.Port, ch.Channel, muted);
        UpdateSolo();
    }

    // Reset button.
    public System.Windows.Input.ICommand ResetCommand { get; }

    public IReadOnlyList<ChannelViewModel> Channels { get; }

    // Standard of the current track (GS, XG, GM…), used to name the instruments. No track: the default one.
    string standard = MidiTools.DefaultStandard;
    public string Standard
    {
        get => standard;
        set
        {
            if (!Set(ref standard, value)) return;
            OnPropertyChanged(nameof(IsXg));
            OnPropertyChanged(nameof(IsGs));
            OnPropertyChanged(nameof(IsSoundFont));
            if (IsSoundFont && shownController == VariationSend) ShownController = ChannelMixer.Volume;
        }
    }

    // SF2 mode: the SoundFont engine has no third effect, the Variation / Delay send (CC94) is not used: greyed in the
    // Sliders list ("(Not used)"); shown, the sliders go back to Volume.
    public bool IsSoundFont => standard == InstrumentDefinitions.Sf2Standard;
    const int VariationSend = 4;   // CC94 (ControllerNames)

    // Another SoundFont loaded (SF2 mode): the names of its presets, on every channel.
    public void SoundFontChanged()
    {
        foreach (var ch in Rows) ch.InstrumentKey = "";
        Refresh();
    }

    // XG mode: the voice map list is shown under the channels.
    public bool IsXg => HasXgBanks;

    // ---------- XG voice map (the list next to the Sliders one): Auto, MU100 Native, MU Basic ----------
    // It tells which version of the 128 capital voices bank LSB 0 plays (see ChannelMixer.VoiceMap): sent to the
    // module, and followed by the names and the maps shown. It belongs to the module, not to the track: kept from
    // one track to the next; not remembered (PowerMIDI starts in Auto: the file's choice), nor written into the saved
    // files.
    public static readonly string[] VoiceMapNames = { "Auto", "MU100 Native", "MU Basic" };
    // Voice map of an item of the list (ChannelMixer.VoiceMapNative = 1, VoiceMapBasic = 0; -1 = Auto) and back.
    static int VoiceMapOfIndex(int index) => index == 0 ? -1 : 2 - index;
    static int IndexOfVoiceMap(int map) => map < 0 ? 0 : 2 - map;

    public int VoiceMapIndex
    {
        get => IndexOfVoiceMap(ChannelMixer.VoiceMapOverride);
        set
        {
            if (value < 0 || value >= VoiceMapNames.Length || value == VoiceMapIndex) return;
            Run(() =>
            {
                ChannelMixer.SetVoiceMap(output(), VoiceMapOfIndex(value));
                setStatus(value == 0 ? "XG voice map: Auto (file choice)" : $"XG voice map: {VoiceMapNames[value]}");
                foreach (var ch in Channels) { ch.InstrumentKey = ""; ch.MapKey = ""; }
                Refresh();
            });
            OnPropertyChanged();
        }
    }

    // ---------- GS default map (the same list, in GS mode): Auto, SC-8850, SC-88Pro, SC-88, SC-55 ----------
    // Map played by bank LSB 0 (see ChannelMixer.GsDefaultMap): sent to the module, followed by the names and the
    // map selectors. Kept from one track to the next; not remembered (PowerMIDI starts in Auto), nor written into the
    // saved files.
    public static readonly string[] GsDefaultMapNames = { "Auto", "SC-8850", "SC-88Pro", "SC-88", "SC-55" };
    // Map of an item of the list (the newest module first, as in the map selectors of the channels) and back.
    static int GsMapOfIndex(int index) => index == 0 ? -1 : 5 - index;
    static int GsIndexOfMap(int map) => map >= 1 ? 5 - map : 0;

    public int GsDefaultMapIndex
    {
        get => GsIndexOfMap(ChannelMixer.GsDefaultMapOverride);
        set
        {
            if (value < 0 || value >= GsDefaultMapNames.Length || value == GsDefaultMapIndex) return;
            Run(() =>
            {
                ChannelMixer.SetGsDefaultMap(output(), GsMapOfIndex(value));
                setStatus(value == 0 ? "GS default map: Auto (file choice)" : $"GS default map: {GsDefaultMapNames[value]}");
                foreach (var ch in Channels) { ch.InstrumentKey = ""; ch.MapKey = ""; }
                Refresh();
            });
            OnPropertyChanged();
        }
    }

    // GS mode: the default map list is shown instead of the XG voice map one.
    public bool IsGs => HasGsMaps;

    // Bank LSB of an XG capital voice as it sounds: LSB 0 follows the voice map, LSB 126 is the MU100 Native one
    // (written 0, as in the definition file), LSB 127 the MU Basic one.
    int EffectiveXgLsb(int msb, int lsb)
    {
        if (!HasXgBanks || msb != 0) return lsb;
        if (lsb == 0) return ChannelMixer.VoiceMap == ChannelMixer.VoiceMapBasic ? InstrumentDefinitions.XgBasicLsb : 0;
        return lsb == InstrumentDefinitions.XgNativeLsb ? 0 : lsb;
    }

    // MU50 map offered: the module plays the MU Basic voice map (and the file tells which voices the MU50 has).
    bool HasMu50Map => HasXgBanks && ChannelMixer.VoiceMap == ChannelMixer.VoiceMapBasic && defs.XgMu50Voices.Count > 0;

    // XG map of a voice (see InstrumentDefinitions.XgMapNames).
    int XgMapOfSound(int msb, int lsb, int program) =>
        HasMu50Map ? defs.XgMap(msb, lsb, program, true) : InstrumentDefinitions.XgMap(msb);

    // With the MU50 map (MU Basic voice map), the lists only offer what the MU50 has: the MU50 map, the SFX voices
    // and the drum kits it has. A voice of another map keeps that map, shown in its selector and its list.
    static bool IsMu50ModeMap(int map) => map is InstrumentDefinitions.XgMu50Map or XgSfxMap;
    const int XgSfxMap = 4;

    static bool IsXgCapital(int msb, int lsb) => msb == 0 && lsb is 0 or InstrumentDefinitions.XgNativeLsb or InstrumentDefinitions.XgBasicLsb;

    int shownController;
    public int ShownController
    {
        get => shownController;
        set
        {
            if (!Set(ref shownController, value)) return;
            OnPropertyChanged(nameof(ShownMenuIndex));
            foreach (var ch in Channels) RefreshController(ch);
            RefreshOtherSliders();
        }
    }

    // Controller index of each item of the "Sliders" menu: Modulation, Volume, Expression, then the ChannelMixer order,
    // Portamento Time last (the same order as the items of the menu in MainWindow.xaml).
    static readonly int[] MenuOrder = new[] { ChannelMixer.Modulation, 0, ChannelMixer.Expression }
        .Concat(Enumerable.Range(1, ChannelMixer.Modulation - 1)).Append(ChannelMixer.PortamentoTime).ToArray();

    // Selected item of the "Sliders" menu.
    public int ShownMenuIndex
    {
        get => Array.IndexOf(MenuOrder, shownController);
        set { if (value >= 0 && value < MenuOrder.Length) ShownController = MenuOrder[value]; }
    }

    // Runs a user action; an error is shown instead of crashing.
    internal void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { showError(ex); }
    }

    // Updates a row without its setters calling the mixer back.
    static void Update(ChannelViewModel ch, Action action)
    {
        ch.Updating = true;
        try { action(); }
        finally { ch.Updating = false; }
    }

    // ---------- Display (main timer, 200 ms) ----------

    public void Refresh()
    {
        foreach (var ch in Channels)
        {
            RefreshController(ch);
            RefreshMap(ch);
            // Only updates the list if something changed, and never while it is open.
            if (!ch.IsListOpen) RefreshInstrument(ch, false);
        }
        RefreshOtherPorts();
    }

    // Sliders only, with the LEDs (30 ms) while playing, so that they follow the fades of the file smoothly (the rest
    // with Refresh, 200 ms). Nothing is done for a slider whose value has not changed (RefreshController).
    public void RefreshSliders()
    {
        foreach (var ch in Channels) RefreshController(ch);
        if (ShowsOtherPorts) RefreshOtherSliders();
    }

    // Activity LEDs (fast timer, 30 ms): an LED stays lit for 100 ms after each Note On,
    // longer than the update interval, so that even a very short note is visible.
    // heldChannel: channel with a note held on the computer keyboard (lit meanwhile), -1 if none.
    public void UpdateLeds(bool playing, int heldChannel = -1, int heldPort = 0)
    {
        long now = DateTime.UtcNow.Ticks;
        foreach (var ch in Channels)
            ch.IsActive = (playing && now - ChannelMixer.LastNoteOn[ch.Channel] < LedHoldTicks) || (heldPort == 0 && ch.Channel == heldChannel);
        if (!ShowsOtherPorts) return;
        var player = OtherPorts?.Invoke();
        foreach (var ch in OtherChannels)
            ch.IsActive = (player != null && playing && now - player.LastNoteOn(ch.Port, ch.Channel) < LedHoldTicks) ||
                          (heldPort == ch.Port && ch.Channel == heldChannel);
    }

    // Click on a channel number: keyboard mode on that port and channel (set by the main view model).
    public Action<int, int> KeyboardToggle { get; set; }

    // Text of a value: 0..127; pan: L64..C..R63 (64 = center);
    // envelope, filter and vibrato (index 5 to 12): relative to 64, from -64 to +63 (0 = original sound).
    public static string FormatControllerValue(int k, int value)
    {
        if (k >= 5 && k < ChannelMixer.Modulation) return MidiTools.FormatSigned(value - 64);
        if (k != 1) return value.ToString();
        if (value == 64) return "C";
        return value < 64 ? $"L{64 - value}" : $"R{value - 64}";
    }

    // MT-32: its pan is reversed compared to GS / XG / GM (CC10 0 = right, 127 = left). The values sent and
    // saved stay the MT-32 ones; only the slider and the text are flipped, so that left stays on the left.
    bool IsReversedPan(int k) => k == 1 && Standard == "MT-32";

    // Slider position <-> MIDI value (the same, except for the MT-32 pan: 128 - value, 64 = center).
    int ToSlider(int k, int value) => IsReversedPan(k) ? Math.Min(127, 128 - value) : value;
    int FromSlider(int k, int position) => IsReversedPan(k) ? Math.Min(127, 128 - position) : position;

    // Text of a value of the displayed controller, as heard (MT-32 pan: 0 = R64).
    string FormatShownValue(int k, int value) =>
        !IsReversedPan(k) ? FormatControllerValue(k, value) : value == 64 ? "C" : value < 64 ? $"R{64 - value}" : $"L{value - 64}";

    // Slider and displayed value: fixed value (in blue, underlined for the whole track) while it replaces the file's,
    // otherwise last value from the file.
    void RefreshController(ChannelViewModel ch)
    {
        int k = shownController, c = ch.Channel;
        int value = ChannelMixer.Value(k, c);
        bool isFixed = ChannelMixer.IsActive(k, c), hasFixed = ChannelMixer.IsFixed(k, c), wholeTrack = hasFixed && ChannelMixer.CcWholeTrack[k, c];
        int fileValue = ChannelMixer.FileValue(k, c), fixedValue = ChannelMixer.FixedValue(k, c);
        int position = ToSlider(k, value);
        var key = $"{k}/{value}/{isFixed}/{hasFixed}/{wholeTrack}/{fixedValue}/{fileValue}/{IsReversedPan(k)}";
        if (key == ch.ShownKey && (int)Math.Round(ch.Value) == position) return;
        ch.ShownKey = key;

        var text = FormatShownValue(k, value);
        var fixedText = FormatShownValue(k, fixedValue);
        var name = ControllerNames[k];
        var scope = wholeTrack ? "for whole track" : "until first change";
        Update(ch, () =>
        {
            ch.Value = position;
            ch.ValueText = text;
            ch.IsFixed = isFixed;
            ch.IsWholeTrack = isFixed && wholeTrack;
            ch.SliderToolTip = isFixed ? $"{name} fixed at {text} {scope} (file: {FormatShownValue(k, fileValue)})"
                             : hasFixed ? $"{name} from file: {text} (fixed at {fixedText} until first change, passed)"
                             : $"{name} from file: {text}";
            if (k == ChannelMixer.PortamentoTime)
                ch.SliderToolTip += isFixed ? $"\nPortamento {(value > 0 ? "on" : "off")} (CC65)" : "\nMoving slider turns portamento on (CC65), 0 turns it off";
            ch.ValueToolTip = hasFixed ? $"Fixed {scope}. Right click: {(wholeTrack ? "until first change" : "for whole track")}" : null;
        });
    }

    // A drum kit in the Mixer tab (closed list, "File instrument" of the open one, tooltip): its name alone, without the
    // "Drums · " of InstrumentDefinitions (kept in the Event Editor and the status line).
    const string DrumsPrefix = "Drums · ";
    static string WithoutDrumsPrefix(string name) => name.StartsWith(DrumsPrefix, StringComparison.Ordinal) ? name[DrumsPrefix.Length..] : name;
    static string ShownName(InstrumentInfo info) => info.Drum ? WithoutDrumsPrefix(info.Name) : info.Name;

    // Instrument of a channel: name only (closed list). force: even if nothing changed.
    internal void RefreshInstrument(ChannelViewModel ch, bool force = true)
    {
        int c = ch.Channel;
        if (ch.ListShown) { ch.ListShown = false; force = true; }   // list closed since it was last opened
        var key = $"{Standard}/{ChannelMixer.XgMode}/{ChannelMixer.VoiceMap}/{ChannelMixer.GsDefaultMap}/{ChannelMixer.Used[c]}/{ChannelMixer.Program[c]}/{ChannelMixer.BankMsb[c]}/{ChannelMixer.BankLsb[c]}/" +
                  $"{ChannelMixer.Passage[c]}/{OtherPassages(c)}/" +
                  $"{ChannelMixer.RhythmPart[c]}/{ChannelMixer.RhythmOverride[c]}/{ChannelMixer.Override[c]}/" +
                  $"{ChannelMixer.OverrideMsb[c]}/{ChannelMixer.OverrideLsb[c]}/{ChannelMixer.OverrideProgram[c]}/{GetSharedKit(c)}/{ChannelMixer.SysExPatch[c]}/{Mt32Patches.Version}";
        if (!force && key == ch.InstrumentKey) return;
        ch.InstrumentKey = key;

        var fileInfo = GetFileInstrument(c);
        var currentInfo = GetCurrentInstrument(c);
        // Kit set by another channel of the same drum part (the module plays it on this channel too).
        var shared = GetSharedKit(c);
        var ownSound = ChannelMixer.Override[c]
            ? (ChannelMixer.OverrideMsb[c], ChannelMixer.OverrideLsb[c], ChannelMixer.OverrideProgram[c])
            : (ChannelMixer.BankMsb[c], ChannelMixer.BankLsb[c], ChannelMixer.Program[c]);
        var sharedText = shared is { } kit && kit != ownSound ? $" · kit of drum part {ChannelMixer.Rhythm(c)}" : "";
        string name, tooltip;
        InstrumentState state;
        if (!ChannelMixer.Used[c])
        {
            (name, state, tooltip) = ("—", InstrumentState.Unused, "Channel unused so far");
        }
        else if (ChannelMixer.Override[c] || ChannelMixer.RhythmOverride[c] >= 0)
        {
            int part = ChannelMixer.RhythmOverride[c];
            var partText = part > 0 ? (IsSoundFont ? " · drum kit" : $" · drum part {part}") : part == 0 ? " · normal part" : "";
            (name, state, tooltip) = (currentInfo.Name, InstrumentState.Manual, $"{currentInfo.Detail}{partText}{sharedText} (file: {ShownName(fileInfo)})");
        }
        else (name, state, tooltip) = (currentInfo.Name, InstrumentState.File, $"{currentInfo.Detail}{sharedText}");
        // The choice applies to the passage being played (until the next Program Change of the file).
        int others = OtherPassages(c);
        if (ChannelMixer.Override[c]) tooltip += "\nChosen for this passage (until next Program Change of file)";
        if (others > 0) tooltip += $"\nInstrument changed in {others} other passage{(others > 1 ? "s" : "")}";

        // Instrument set by the SysEx of the file, not the one chosen in the interface (shown in green):
        // XG, by a Multi Part message; MT-32, a program whose patch was redefined (ResolveSound names its timbre),
        // or a timbre written straight into the part.
        bool sysExPatch = HasXgBanks && ChannelMixer.SysExPatch[c] && state == InstrumentState.File;
        if (Standard == "MT-32" && state == InstrumentState.File && !currentInfo.Drum)
        {
            var partName = Mt32Patches.PartName(c, defs.Mt32Voices);
            if (partName != null) name = partName;
            sysExPatch = partName != null || Mt32Patches.IsCustom(ChannelMixer.Program[c]);
        }
        if (sysExPatch) tooltip += " · set by SysEx";
        if (currentInfo.Drum) name = WithoutDrumsPrefix(name);

        var display = new InstrumentChoice { Text = name, IsDisplay = true };
        Update(ch, () =>
        {
            ch.IsDrum = currentInfo.Drum;
            ch.InstrumentItems = new[] { display };
            ch.SelectedInstrument = display;
            ch.InstrumentState = state;
            ch.IsInstrumentMissing = state != InstrumentState.Unused && currentInfo.Missing;
            ch.IsSysExPatch = sysExPatch;
            ch.InstrumentToolTip = tooltip;
        });
    }

    // Passages of a channel other than the one being played with an instrument chosen.
    static int OtherPassages(int c) => ChannelMixer.Instruments().Count(x => x.Channel == c && x.Passage != ChannelMixer.Passage[c]);

    // Is a channel playing drums right now? (Same rules as the instrument names; called for each note by the
    // playback thread when the pitch is shifted: only reads the mixer state.)
    public bool IsDrumChannel(int c) => Standard switch
    {
        "XG" => GetCurrentSound(c).Msb is 126 or 127,
        "GM2" => InstrumentDefinitions.IsGm2Drum(c, GetCurrentSound(c).Msb),
        // SF2: a drum channel of the engine playing a kit (not an instrument of bank 128, see IsSoundFontKit).
        InstrumentDefinitions.Sf2Standard => IsSoundFontDrumType(c) && defs.IsSoundFontKit(GetCurrentSound(c).Program),
        "GS" or "MT-32" => ChannelMixer.Rhythm(c) > 0,
        _ => c == 9,
    };

    // SF2: is a channel a drum channel of the engine (it plays the presets of bank 128)?
    bool IsSoundFontDrumType(int c) => SoundFontRhythm(c, GetCurrentSound(c).Msb, ChannelMixer.Rhythm(c)) > 0;

    // SF2: the drum part a channel plays with a bank MSB, as the engine plays it: in an XG or GM2 track, by the bank
    // (InstrumentDefinitions.SoundFontBankDrum); otherwise the GS drum part given (Use for Rhythm Part).
    internal static int SoundFontRhythm(int c, int msb, int rhythm) =>
        InstrumentDefinitions.SoundFontBankDrum(c, msb) is bool drum ? (drum ? 1 : 0) : rhythm;

    // SF2, XG or GM2 track: the bank sent with a sound or kit of the list (whose banks are the SoundFont's, kits on 0), so
    // that the channel stays a drum or a normal channel by the rule of the mode (see SoundFontBankDrum): a kit on the
    // drum bank (XG 127, or 126 if the channel is on it; GM2 120); a sound on a bank that would make drums of it, on the
    // normal one instead (XG 0, GM2 121: the engine plays bank 0, the SoundFont having no bank 121). Other modes: the
    // list's bank.
    static int SoundFontChoiceMsb(int c, int listMsb, bool kit, int currentMsb)
    {
        if (ChannelMixer.XgMode) return kit ? (currentMsb == 126 ? 126 : 127) : InstrumentDefinitions.IsXgDrumBank(listMsb) ? 0 : listMsb;
        if (ChannelMixer.Gm2Mode)
            return kit ? InstrumentDefinitions.Gm2DrumMsb : InstrumentDefinitions.IsGm2Drum(c, listMsb) ? InstrumentDefinitions.Gm2MelodicMsb : listMsb;
        return listMsb;
    }

    // Name of a sound on a channel, in the current standard (insertion descriptions).
    public string InstrumentName(int c, int msb, int lsb, int program) => ResolveSound(c, program, msb, lsb, ChannelMixer.Rhythm(c)).Name;

    // Instrument of a sound on a channel. XG: the capital voice follows the voice map, also when it is the fallback
    // of a variation the module does not have.
    InstrumentInfo ResolveSound(int c, int program, int msb, int lsb, int rhythm)
    {
        if (IsSoundFont) rhythm = SoundFontRhythm(c, msb, rhythm);
        var info = defs.Resolve(Standard, c, program, msb, EffectiveXgLsb(msb, lsb), rhythm);
        if (info.Missing && !info.Drum && HasXgBanks && msb == 0 && ChannelMixer.VoiceMap == ChannelMixer.VoiceMapBasic)
            info = info with { Name = defs.Resolve(Standard, c, program, 0, InstrumentDefinitions.XgBasicLsb, rhythm).Name };
        // MT-32: the timbre the program plays by the patch table of the file (see Mt32Patches).
        if (Standard == "MT-32" && !info.Drum && defs.Mt32Voices.Count > 0 && Mt32Patches.IsCustom(program))
            info = info with { Name = Mt32Patches.ProgramName(program, defs.Mt32Voices) };
        return info;
    }

    // Instrument requested by the file on a channel (ignoring the manual choice).
    InstrumentInfo GetFileInstrument(int c) =>
        ResolveSound(c, ChannelMixer.Program[c], ChannelMixer.BankMsb[c], ChannelMixer.BankLsb[c], ChannelMixer.RhythmPart[c]);

    // Kit currently played by the GS drum part of a channel (the last one sent to any of its channels),
    // or null if the channel is not on a drum part or the kit is not known yet.
    (int Msb, int Lsb, int Program)? GetSharedKit(int c)
    {
        if (Standard != "GS") return null;
        int part = ChannelMixer.Rhythm(c);
        if (part is not (1 or 2) || ChannelMixer.DrumKitProgram[part] < 0) return null;
        return (ChannelMixer.DrumKitMsb[part], ChannelMixer.DrumKitLsb[part], ChannelMixer.DrumKitProgram[part]);
    }

    // Current sound on a channel: on a drum part, the kit of the part; otherwise the manual choice, or the file's.
    (int Msb, int Lsb, int Program) GetCurrentSound(int c) => GetSharedKit(c) ?? (ChannelMixer.Override[c]
        ? (ChannelMixer.OverrideMsb[c], ChannelMixer.OverrideLsb[c], ChannelMixer.OverrideProgram[c])
        : (ChannelMixer.BankMsb[c], ChannelMixer.BankLsb[c], ChannelMixer.Program[c]));

    // Instrument actually played on a channel: current sound and drum part (manual choices included).
    InstrumentInfo GetCurrentInstrument(int c)
    {
        var (msb, lsb, program) = GetCurrentSound(c);
        return ResolveSound(c, program, msb, lsb, ChannelMixer.Rhythm(c));
    }

    // Sounds offered for a channel (drum kits on a drum part) and position of the current sound in that list (-1 if missing).
    (IReadOnlyList<InstrumentChoice> Choices, int Index, int Program, InstrumentInfo FileInfo) GetChannelChoices(int c)
    {
        var fileInfo = GetFileInstrument(c);
        var (msb, lsb, program) = GetCurrentSound(c);
        // SF2: the presets of bank 128 on a drum channel, kits or not (the engine plays them there).
        bool drum = IsSoundFont ? IsSoundFontDrumType(c) : GetCurrentInstrument(c).Drum;
        // XG: the list of the map of the sound. The MU50 map lists a capital voice once (bank LSB 0), whatever
        // bank asked for it; the 2000 map has its three banks (0, 126 = MU100 Native, 127 = MU Basic).
        int xgMap = HasXgBanks ? XgMapOfSound(msb, lsb, program) : 0;
        if (HasXgBanks && IsXgCapital(msb, lsb) && xgMap == InstrumentDefinitions.XgMu50Map) lsb = 0;
        // A voice of a map the MU Basic voice map does not offer (VL, MEX…): the list of its own map, as its map selector.
        var choices = defs.GetChoices(Standard, drum, HasXgBanks ? xgMap : lsb, HasMu50Map && (drum || IsMu50ModeMap(xgMap)));
        // MT-32: the programs named by the patch table of the file.
        if (Standard == "MT-32" && !drum && defs.Mt32Voices.Count > 0)
            choices = choices.Select(x => !Mt32Patches.IsCustom(x.Program) ? x : new InstrumentChoice
                { Text = $"{x.Program + 1:000} {Mt32Patches.ProgramName(x.Program, defs.Mt32Voices)}", Msb = x.Msb, Lsb = x.Lsb, Program = x.Program }).ToList();
        // GM2: the list has MSB 120 (kits) / 121 (sounds); a file without these banks plays the same sounds.
        if (HasGm2Banks) (msb, lsb) = drum ? (InstrumentDefinitions.Gm2DrumMsb, 0)
                                           : (InstrumentDefinitions.Gm2MelodicMsb, msb == InstrumentDefinitions.Gm2MelodicMsb ? lsb : 0);
        // XG: a board voice asked by the other bank of its songs is listed by its own (see InstrumentDefinitions.XgListedMsb).
        if (HasXgBanks) msb = InstrumentDefinitions.XgListedMsb(msb);
        // SF2: the preset played (bank 0 when the SoundFont does not have the one asked for).
        if (Standard == InstrumentDefinitions.Sf2Standard && !drum) msb = defs.SoundFontBank(msb, program);
        // In GS, the LSB only selects the map: compare program and MSB only. SF2: the bank LSB is ignored, and a drum
        // channel ignores the MSB too (its kits are those of bank 128): the program alone.
        bool compareLsb = Standard is "XG" or "GM2";
        bool compareMsb = !(Standard == InstrumentDefinitions.Sf2Standard && drum);
        int index = -1;
        for (int i = 0; i < choices.Count; i++)
        {
            var x = choices[i];
            if (x.Program == program && (!compareMsb || x.Msb == msb) && (!compareLsb || x.Lsb == lsb)) { index = i; break; }
        }
        return (choices, index, program, fileInfo);
    }

    // Opening the list: back to the file's instrument (in this passage; in all of them, when other passages of the
    // channel have an instrument chosen), in GS the normal part and the two drum parts (in XG the
    // normal voices, drum kits and SFX kits; in GM2 the normal sounds and drum kits), then all the sounds (or kits)
    // of the current standard / map,
    // with the current one selected.
    internal void OpenInstrumentList(ChannelViewModel ch)
    {
        var (choices, index, _, fileInfo) = GetChannelChoices(ch.Channel);
        var items = new List<InstrumentChoice> { new() { Text = $"↺ File instrument ({ShownName(fileInfo)})", IsReset = true } };
        int others = OtherPassages(ch.Channel);
        if (others > 0)
            items.Add(new InstrumentChoice { Text = $"↺ File instrument passage ({others} other{(others > 1 ? "s" : "")} changed)", IsReset = true, AllPassages = true });
        if (HasGsMaps)
        {
            int rhythm = ChannelMixer.Rhythm(ch.Channel);
            foreach (int part in new[] { 0, 1, 2 })
            {
                var text = part == 0 ? "Assign to Normal part" : $"Assign to Drum part {part}";
                items.Add(new InstrumentChoice { Text = text + (rhythm == part ? "  ✓" : ""), AssignPart = part });
            }
        }
        else if (BankKinds is { } kinds)
        {
            int kind = CurrentBankKind(ch.Channel);
            foreach (var (bank, text) in kinds)
                items.Add(new InstrumentChoice { Text = text + (kind == bank ? "  ✓" : ""), AssignXgBank = bank });
        }
        else if (IsSoundFont)
        {
            // SF2, a track of another mode than XG: the GS drum part (Use for Rhythm Part), which the engine plays; a kit
            // of its own on each channel (no drum part shared as on a GS module).
            int rhythm = ChannelMixer.Rhythm(ch.Channel) > 0 ? 1 : 0;
            foreach (var (part, text) in Sf2Parts)
                items.Add(new InstrumentChoice { Text = text + (rhythm == part ? "  ✓" : ""), AssignPart = part });
        }
        items.AddRange(choices);
        Update(ch, () =>
        {
            ch.AllItems = items;
            ch.SearchText = "";
            ch.InstrumentItems = items;
            ch.SelectedInstrument = index >= 0 ? choices[index] : null;
        });
        ch.ListShown = true;
    }

    // Search box of the open list: the sounds whose name contains the text, without the file / assign entries;
    // the current sound stays selected if it is one of them.
    internal void FilterInstrumentList(ChannelViewModel ch)
    {
        var text = ch.SearchText.Trim();
        var items = text == "" ? ch.AllItems : Matches(ch.AllItems, text);
        var selected = ch.SelectedInstrument;
        Update(ch, () =>
        {
            ch.InstrumentItems = items;
            ch.SelectedInstrument = selected != null && items.Contains(selected) ? selected : null;
        });
    }

    // Sounds whose name contains the text; a variation found (indented: "      · Water Piano") comes under its base sound
    // (the program it belongs to, "001 Piano 1"), listed too even when its name does not match, so that it is not shown
    // under the base sound of another program.
    static List<InstrumentChoice> Matches(IReadOnlyList<InstrumentChoice> all, string text)
    {
        var found = new List<InstrumentChoice>();
        InstrumentChoice baseSound = null;
        foreach (var i in all)
        {
            if (i.IsReset || i.AssignPart != null || i.AssignXgBank != null || i.IsDisplay) continue;
            bool variation = i.Text.StartsWith(' ');
            if (!variation) baseSound = i;
            if (!i.Text.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
            if (variation && baseSound != null && !found.Contains(baseSound)) found.Add(baseSound);
            found.Add(i);
        }
        return found;
    }

    // Enter in the search box: the first sound found is chosen.
    internal void ChooseFirstMatch(ChannelViewModel ch)
    {
        var text = ch.SearchText.Trim();
        if (text == "") return;
        // The first one whose name matches (not a base sound listed only above its variations).
        var first = ch.InstrumentItems.FirstOrDefault(i => !i.IsReset && i.AssignPart == null && i.AssignXgBank == null && !i.IsDisplay &&
                                                           i.Text.Contains(text, StringComparison.OrdinalIgnoreCase));
        if (first != null) ch.SelectedInstrument = first;
    }

    internal void SelectInstrument(int c, InstrumentChoice item)
    {
        if (item == null || item.IsDisplay) return;
        if (item.IsReset)
        {
            // Back to the file: its instrument (in this passage, or in all of them) and its drum part.
            ChannelMixer.ClearOverride(output(), c, item.AllPassages);
            if (ChannelMixer.RhythmOverride[c] >= 0) ChannelMixer.ClearRhythmOverride(output(), c);
            setStatus(item.AllPassages ? $"Channel {c + 1}: file instruments in all passages" : $"Channel {c + 1}: file instrument");
        }
        else if (item.AssignPart is int sf2Part && IsSoundFont) SelectSoundFontPart(c, sf2Part);
        else if (item.AssignPart is int part)
        {
            // Joining a drum part whose kit was chosen by hand on another channel: same kit (the module
            // has a single kit per drum part), instead of changing it for the whole part.
            int source = part > 0 ? DrumPartChannels(part).FirstOrDefault(o => o != c && ChannelMixer.Override[o], -1) : -1;
            if (source >= 0)
                ChannelMixer.SetOverride(null, c, ChannelMixer.OverrideMsb[source], ChannelMixer.OverrideLsb[source], ChannelMixer.OverrideProgram[source]);
            ChannelMixer.SetRhythmOverride(output(), c, part);
            setStatus(part == 0 ? $"Channel {c + 1}: normal part — choose its sound in list"
                    : source >= 0 ? $"Channel {c + 1}: drum part {part}, with its kit (chosen on channel {source + 1})"
                    : $"Channel {c + 1}: drum part {part} — choose its drum kit in list");
        }
        else if (item.AssignXgBank is int bank)
        {
            SelectBankKind(c, bank);
        }
        else
        {
            // A drum kit is shared by all the channels of a drum part: the choice applies to each of them.
            int drumPart = HasGsMaps ? ChannelMixer.Rhythm(c) : 0;
            var targets = drumPart > 0 ? DrumPartChannels(drumPart) : new List<int> { c };
            int sentLsb = item.Lsb;
            // SF2, XG or GM2 track: the bank that keeps the kind of the channel (see SoundFontChoiceMsb).
            int sentMsb = IsSoundFont ? SoundFontChoiceMsb(c, item.Msb, IsSoundFontDrumType(c), GetCurrentSound(c).Msb) : item.Msb;
            foreach (int t in targets) ChannelMixer.SetOverride(output(), t, sentMsb, sentLsb, item.Program);
            var others = targets.Where(t => t != c).Select(t => (t + 1).ToString()).ToList();
            setStatus($"Channel {c + 1}: MSB {sentMsb} / LSB {sentLsb} / PC {item.Program + 1}" +
                      (others.Count > 0 ? $" — also on channel {string.Join(", ", others)} (drum part {drumPart})" : ""));
            foreach (int t in targets.Where(t => t != c)) RefreshInstrument(Channels[t]);
        }
        Channels[c].InstrumentKey = "";   // refresh the name (now, or when the list closes)
        if (!Channels[c].IsListOpen) RefreshInstrument(Channels[c]);
    }

    // ---------- XG and GM2: normal sounds, drum kits (XG: SFX kits) ----------
    // The bank makes a channel a drum channel. XG: MSB 127 = drum kits, 126 = SFX kits, other = voices.
    // GM2: MSB 120 = drum kits, 121 = melodic sounds (without either, channel 10 = drums).
    // Each channel has its own kit (no sharing as in GS).

    bool HasXgBanks => Standard == "XG" && defs.XgVoices.Count > 0;
    bool HasGm2Banks => Standard == "GM2" && defs.Gm2Voices.Count > 0;
    // SF2 mode, XG or GM2 track: drum kits by the bank, as in XG and GM2 (see SoundFontRhythm); no SFX kit (none in a
    // SoundFont).
    bool HasSoundFontXgBanks => IsSoundFont && ChannelMixer.XgMode;
    bool HasSoundFontGm2Banks => IsSoundFont && ChannelMixer.Gm2Mode;

    static readonly (int Bank, string Text)[] XgKinds = { (0, "Assign to Normal part"), (127, "Assign to Drum kit"), (126, "Assign to SFX kit") };
    static readonly (int Bank, string Text)[] Gm2Kinds =
        { (InstrumentDefinitions.Gm2MelodicMsb, "Assign to Normal part"), (InstrumentDefinitions.Gm2DrumMsb, "Assign to Drum kit") };
    static readonly (int Bank, string Text)[] Sf2XgKinds = { (0, "Assign to Normal part"), (127, "Assign to Drum kit") };
    // SF2 mode, another track: the GS drum part (0 normal, 1 drums).
    static readonly (int Part, string Text)[] Sf2Parts = { (0, "Assign to Normal part"), (1, "Assign to Drum kit") };

    // "Assign to …" entries of the current standard (null: none, GS parts or SF2 parts).
    (int Bank, string Text)[] BankKinds => HasXgBanks ? XgKinds : HasGm2Banks || HasSoundFontGm2Banks ? Gm2Kinds : HasSoundFontXgBanks ? Sf2XgKinds : null;

    // Bank kind (the MSB of its "Assign to …" entry) of a sound played on a channel (any port).
    int BankKind(int c, int msb) => HasGm2Banks || HasSoundFontGm2Banks
        ? (InstrumentDefinitions.IsGm2Drum(c, msb) ? InstrumentDefinitions.Gm2DrumMsb : InstrumentDefinitions.Gm2MelodicMsb)
        : msb is 126 or 127 ? msb : 0;
    int CurrentBankKind(int c) => BankKind(c, GetCurrentSound(c).Msb);

    static string KindName(int bank) => bank switch { 127 or InstrumentDefinitions.Gm2DrumMsb => "drum kit", 126 => "SFX kit", _ => "normal part" };

    // Moves a channel to normal sounds, drum kits or (XG) SFX kits. Already there: nothing changes. If the file's
    // own instrument is of that kind, back to it; otherwise the first one of the kind (the first piano, the
    // Standard Kit, the first SFX kit), to be changed in the list.
    void SelectBankKind(int c, int bank)
    {
        if (CurrentBankKind(c) == bank)
        {
            setStatus($"Channel {c + 1}: already on {KindName(bank)}");
            return;
        }
        if (BankKind(c, ChannelMixer.BankMsb[c]) == bank)
        {
            ChannelMixer.ClearOverride(output(), c);
            setStatus($"Channel {c + 1}: {KindName(bank)} — file instrument");
            return;
        }
        ChannelMixer.SetOverride(output(), c, bank, 0, 0);
        setStatus($"Channel {c + 1}: {KindName(bank)} — choose it in list");
    }

    // SF2 mode, a track of another mode than XG: moves a channel to a normal part (0) or a drum kit (1) by the GS drum
    // part, which the engine plays (Use for Rhythm Part), as SelectBankKind: nothing if already there; the file's own part:
    // back to it and to the file's instrument; otherwise the first sound or kit (program 1), to be changed in the list.
    void SelectSoundFontPart(int c, int part)
    {
        int kind = part > 0 ? 127 : 0;   // for KindName
        if ((ChannelMixer.Rhythm(c) > 0 ? 1 : 0) == part)
        {
            setStatus($"Channel {c + 1}: already on {KindName(kind)}");
            return;
        }
        if ((ChannelMixer.RhythmPart[c] > 0 ? 1 : 0) == part)
        {
            ChannelMixer.ClearRhythmOverride(output(), c);
            ChannelMixer.ClearOverride(output(), c);
            setStatus($"Channel {c + 1}: {KindName(kind)} — file instrument");
            return;
        }
        ChannelMixer.SetRhythmOverride(output(), c, part);
        ChannelMixer.SetOverride(output(), c, 0, 0, 0);
        setStatus($"Channel {c + 1}: {KindName(kind)} — choose it in list");
    }

    // An "Assign to …" bank of drum kits (XG drum or SFX kits, GM2 drum kits).
    static bool IsKitBank(int bank) => bank is 126 or 127 or InstrumentDefinitions.Gm2DrumMsb;

    // A row of port B moved to normal sounds or drum kits by the bank (XG, GM2 track), as SelectBankKind: nothing if
    // already there; if the file's instrument there is of that kind, back to it (in this passage); otherwise the first one
    // of the kind (program 1), chosen for the passage, to be changed in the list.
    void SelectOtherBankKind(ChannelViewModel ch, OtherPortsPlayer player, int bank)
    {
        int port = ch.Port, c = ch.Channel;
        bool kit = IsKitBank(bank);
        if (IsOtherDrumChannel(port, c) == kit)
        {
            setStatus($"Channel {ch.Name}: already on {KindName(bank)}");
            return;
        }
        if (player.IsDrum(port, c) == kit)
        {
            player.ClearInstrument(port, c, false);
            setStatus($"Channel {ch.Name}: {KindName(bank)} — file instrument");
            return;
        }
        player.ChooseInstrument(port, c, bank, 0, 0);
        setStatus($"Channel {ch.Name}: {KindName(bank)} — choose it in list");
    }

    // A row of port B moved to a normal part (0) or a drum kit (1) by the GS drum part (a track of another mode), as
    // SelectSoundFontPart: nothing if already there; the file's own part: back to it and to the file's instrument;
    // otherwise the drum part chosen (see PortRhythm) and the first sound or kit (program 1).
    void SelectOtherPart(ChannelViewModel ch, OtherPortsPlayer player, int part)
    {
        int port = ch.Port, c = ch.Channel, kind = part > 0 ? 127 : 0;   // kind: for KindName
        if ((player.Rhythm(port, c) > 0 ? 1 : 0) == part)
        {
            setStatus($"Channel {ch.Name}: already on {KindName(kind)}");
            return;
        }
        if ((player.FileRhythm(port, c) > 0 ? 1 : 0) == part)
        {
            player.ClearRhythm(port, c);
            player.ClearInstrument(port, c, false);
            setStatus($"Channel {ch.Name}: {KindName(kind)} — file instrument");
            return;
        }
        player.SetRhythm(port, c, part);
        player.ChooseInstrument(port, c, 0, 0, 0);
        setStatus($"Channel {ch.Name}: {KindName(kind)} — choose it in list");
    }

    // Channels currently assigned to a GS drum part (1 or 2).
    static List<int> DrumPartChannels(int part) => Enumerable.Range(0, 16).Where(i => ChannelMixer.Rhythm(i) == part).ToList();

    // Wheel on the closed list: next / previous sound (with Ctrl: next / previous program; with Shift: map).
    internal void StepInstrumentOrMap(int c, WheelStep step)
    {
        if (step.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift)) StepMap(c, step.Direction);
        else StepInstrument(c, step.Direction, step.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control));
    }

    // Next (+1) or previous (-1) sound. With byProgram, skips the variations and moves to the next / previous program.
    void StepInstrument(int c, int direction, bool byProgram)
    {
        var (choices, currentIndex, currentProgram, _) = GetChannelChoices(c);
        if (StepTarget(choices, currentIndex, currentProgram, direction, byProgram) is not { } target) return;
        SelectInstrument(c, target);
        Refresh();
    }

    // The sound a step of the wheel goes to in a list, from the current one (its place, or -1 and its program when it is
    // not in the list); null: none (end of the list).
    static InstrumentChoice StepTarget(IReadOnlyList<InstrumentChoice> choices, int currentIndex, int currentProgram, int direction, bool byProgram)
    {
        if (choices.Count == 0) return null;
        int index = currentIndex;
        if (index < 0)
        {
            // Current sound missing from the list: start from the first sound with the same program (or the next one).
            index = 0;
            while (index < choices.Count - 1 && choices[index].Program < currentProgram) index++;
            if (direction > 0) index--;
        }

        int target;
        if (byProgram)
        {
            int program = choices[Math.Max(index, 0)].Program;
            target = index;
            do { target += direction; } while (target >= 0 && target < choices.Count && choices[target].Program == program);
            if (target < 0 || target >= choices.Count) return null;
            // Previous program: go to its first sound (the base sound), not its last variation.
            program = choices[target].Program;
            while (direction < 0 && target > 0 && choices[target - 1].Program == program) target--;
        }
        else target = Math.Max(0, Math.Min(choices.Count - 1, index + direction));
        return target == currentIndex ? null : choices[target];
    }

    // ---------- Maps: Sound Canvas maps in GS, MU2000 maps in XG ----------

    // GS maps in GS.
    bool HasGsMaps => Standard == "GS" && defs.GsVoices.Count > 0;

    // XG map of the sound of a channel; 0 on a drum kit (the maps are for the voices).
    int XgMapOf(int c)
    {
        var (msb, lsb, program) = GetCurrentSound(c);
        return msb is 126 or 127 ? 0 : XgMapOfSound(msb, lsb, program);
    }

    static int MapFromLsb(int lsb) => lsb >= 1 && lsb <= 4 ? lsb : ChannelMixer.GsDefaultMap;

    // Map selector of a channel: map of the current sound; disabled outside GS and XG, and on an XG drum kit.
    void RefreshMap(ChannelViewModel ch)
    {
        bool gs = HasGsMaps, xg = HasXgBanks;
        int map = gs ? MapFromLsb(GetCurrentSound(ch.Channel).Lsb) : xg ? XgMapOf(ch.Channel) : 0;
        var key = $"{gs}/{xg}/{map}/{ChannelMixer.VoiceMap}/{ChannelMixer.GsDefaultMap}";
        if (key == ch.MapKey) return;
        ch.MapKey = key;
        IReadOnlyList<MapChoice> items = HasMu50Map ? XgMapChoicesMu50 : xg ? XgMapChoices : GsMapChoicesUpTo(NewestGsMap);
        // A sound of a map the mode does not offer (an SC-8850 sound with the SC-88Pro map chosen, a VL voice with the MU
        // Basic voice map): that map is still shown, at the end of the list of this channel only; its tooltip says so.
        bool outside = map > 0 && !items.Any(m => m.Map == map);
        if (outside)
            items = items.Append(gs ? GsMapChoices.First(m => m.Map == map)
                                    : XgMapChoices.FirstOrDefault(m => m.Map == map) ?? new MapChoice(InstrumentDefinitions.XgMapNames[map], map)).ToList();
        var outsideText = !outside ? "" : gs ? $" (not on {InstrumentDefinitions.GsMapNames[NewestGsMap]})" : " (not in MU Basic)";
        Update(ch, () =>
        {
            ch.MapItems = items;
            ch.MapEnabled = map > 0;
            ch.SelectedMap = items.FirstOrDefault(m => m.Map == map);
            ch.MapToolTip = gs ? $"Map of channel {ch.Channel + 1}: {InstrumentDefinitions.GsMapNames[map]}{outsideText}"
                          : xg ? (map > 0 ? $"Map of channel {ch.Channel + 1}: {InstrumentDefinitions.XgMapNames[map]}{outsideText}" : "Maps: not for drum kits")
                          : "Maps: GS and XG only";
        });
    }

    // Next / previous map in the order of the list: the same sound in GS (SC-8850 → SC-88Pro → SC-88 → SC-55, the
    // list starting with the newest map); in XG, see SetXgMap.
    internal void StepMap(int c, int direction)
    {
        if (HasGsMaps)
        {
            int target = MapFromLsb(GetCurrentSound(c).Lsb) - direction;
            if (target >= 1 && target <= NewestGsMap) SetChannelMap(c, target);
        }
        else if (HasXgBanks)
        {
            // In the order of the list.
            var items = Channels[c].MapItems;
            int current = XgMapOf(c), index = current > 0 ? items.ToList().FindIndex(m => m.Map == current) : -1;
            if (index >= 0 && index + direction >= 0 && index + direction < items.Count) SetChannelMap(c, items[index + direction].Map);
        }
    }

    // XG: moves a channel to another map of the MU2000.
    // - From a voice of bank MSB 0 the MU50 does not have to the MU50 map: the capital voice of the same program
    //   (plain bank LSB 0).
    // - To another family (ModEx, SFX, Sampl, GM2, or back to the voices): the file's own sound if it is of that
    //   family, otherwise its first sound, to be changed in the list.
    void SetXgMap(int c, int target)
    {
        var (_, _, program) = GetCurrentSound(c);
        int current = XgMapOf(c);
        if (current == 0 || target == current) return;
        var name = InstrumentDefinitions.XgMapNames[target];
        if (current == InstrumentDefinitions.XgNativeMap && target == InstrumentDefinitions.XgMu50Map)
        {
            ChannelMixer.SetOverride(output(), c, 0, 0, program);
            setStatus($"Channel {c + 1}: map {name} — {GetCurrentInstrument(c).Name}");
        }
        else if (!(ChannelMixer.BankMsb[c] is 126 or 127) && XgMapOfSound(ChannelMixer.BankMsb[c], ChannelMixer.BankLsb[c], ChannelMixer.Program[c]) == target)
        {
            ChannelMixer.ClearOverride(output(), c);
            setStatus($"Channel {c + 1}: map {name} — file instrument");
        }
        else
        {
            var first = defs.GetChoices("XG", false, target, HasMu50Map).FirstOrDefault();
            if (first == null) return;
            ChannelMixer.SetOverride(output(), c, first.Msb, first.Lsb, first.Program);
            setStatus($"Channel {c + 1}: map {name} — choose sound in list");
        }
        Channels[c].InstrumentKey = "";
    }

    // Moves a channel to another map. GS: the same sound (program and variation) in that map; if the variation
    // does not exist there: base sound of the same family, then the capital tone. XG: see SetXgMap.
    internal void SetChannelMap(int c, int target)
    {
        var ch = Channels[c];
        ch.MapKey = "";   // resync the selector (e.g. map without this kit)
        if (HasGsMaps)
        {
            var (msb, lsb, program) = GetCurrentSound(c);
            if (target != MapFromLsb(lsb))
            {
                bool drum = GetCurrentInstrument(c).Drum;
                var choices = defs.GetChoices("GS", drum, target);
                InstrumentChoice found = null;
                if (drum) found = choices.FirstOrDefault(x => x.Program == program) ?? choices.FirstOrDefault();
                else
                    foreach (var m in new[] { msb, msb - msb % 8, 0 })
                    {
                        found = choices.FirstOrDefault(x => x.Program == program && x.Msb == m);
                        if (found != null) break;
                    }
                if (found != null) SelectInstrument(c, found);
            }
        }
        else if (HasXgBanks) SetXgMap(c, target);
        Refresh();
    }

    // ---------- Controllers ----------

    // Moved by the user: the value of the displayed controller is fixed, the file no longer changes it until the first
    // change of that controller in the music (see ControllerPassages), or in the whole track.
    internal void SetController(int c, int position)
    {
        ChannelMixer.SetController(output(), shownController, c, FromSlider(shownController, position));
        RefreshController(Channels[c]);
    }

    // Right click: back to the file value.
    internal void ClearController(int c)
    {
        ChannelMixer.ClearController(output(), shownController, c);
        RefreshController(Channels[c]);
    }

    // Right click on the value: a fixed value for the whole track, or until the first change again.
    internal void ToggleWholeTrack(int c)
    {
        int k = shownController;
        if (!ChannelMixer.IsFixed(k, c)) return;
        ChannelMixer.SetWholeTrack(output(), k, c, !ChannelMixer.CcWholeTrack[k, c]);
        RefreshController(Channels[c]);
    }

    // ---------- Mute / solo ----------

    // Mutes or unmutes a channel and sends its volume (0 if muted) to the module if send.
    internal void SetMute(int c, bool muted, bool send = true)
    {
        var ch = Channels[c];
        Update(ch, () => ch.IsMuted = muted);
        ChannelMixer.Muted[c] = muted;
        var device = output();
        if (send && device != null) ChannelMixer.Apply(device, c);
        UpdateSolo();
    }

    // The rows solo and mute act on: those of port A, and those of port B while shown.
    IEnumerable<ChannelViewModel> SoloRows => ShowsOtherPorts ? Rows : Channels;

    static bool IsRowMuted(ChannelViewModel row) => row.Port == 0 ? ChannelMixer.Muted[row.Channel] : row.IsMuted;

    void SetRowMute(ChannelViewModel row, bool muted)
    {
        if (row.Port == 0) SetMute(row.Channel, muted);
        else SetOtherPortMute(row, muted);
    }

    // Soloed row: the only unmuted one when all the others are muted; null otherwise.
    ChannelViewModel GetSoloRow()
    {
        var open = SoloRows.Where(r => !IsRowMuted(r)).ToList();
        return open.Count == 1 ? open[0] : null;
    }

    // Solo on a row: mutes all the others (port B included while shown). If it is already soloed, unmutes them all.
    internal void ToggleSolo(int c) => ToggleSolo(Channels[c]);

    internal void ToggleSolo(ChannelViewModel row)
    {
        bool alreadySolo = GetSoloRow() == row;
        foreach (var r in SoloRows.ToList())
        {
            bool muted = !alreadySolo && r != row;
            if (IsRowMuted(r) != muted) SetRowMute(r, muted);
        }
        setStatus(alreadySolo ? "Solo cancelled: all channels unmuted" : $"Solo on channel {row.Name}");
    }

    // The soloed row shows "S" in green; the others "M".
    void UpdateSolo()
    {
        var solo = GetSoloRow();
        foreach (var ch in Rows) ch.IsSolo = ch == solo;
    }

    // ---------- Reset ----------

    // Reset button: file controllers, instruments and drum parts, no muted channel.
    public void Reset()
    {
        var device = output();
        foreach (var ch in Channels)
        {
            for (int k = 0; k < ControllerCount; k++) ChannelMixer.ClearController(device, k, ch.Channel);
            RefreshController(ch);
        }
        foreach (var ch in Channels)
            if (ChannelMixer.Muted[ch.Channel]) SetMute(ch.Channel, false);
        foreach (var ch in OtherChannels)   // port B: its mutes and instruments too
            if (ch.IsMuted) SetOtherPortMute(ch, false);
        var player = OtherPorts?.Invoke();
        foreach (var (port, c, _) in PortRhythm.All())
            if (player != null) player.ClearRhythm(port, c);
            else PortRhythm.Remove(port, c);
        foreach (var (port, c) in PortInstruments.All().Select(x => (x.Port, x.Channel)).Distinct().ToList())
            if (player != null) player.ClearInstrument(port, c, true);
            else PortInstruments.Remove(port, c, InstrumentPassages.First, true);
        foreach (var f in PortControllers.All())
            if (player != null) player.ClearController(f.Port, f.Channel, f.K);
            else PortControllers.Remove(f.Port, f.Channel, f.K);
        foreach (var ch in Channels)
        {
            if (ChannelMixer.HasInstruments(ch.Channel)) ChannelMixer.ClearOverride(device, ch.Channel, true);
            if (ChannelMixer.RhythmOverride[ch.Channel] >= 0) ChannelMixer.ClearRhythmOverride(device, ch.Channel);
        }
        Refresh();
    }

    // Clears the manual mixer settings (instruments, drum parts, fixed controllers, muted channels) without
    // sending anything to the module: a reset follows at the start of the next track. Returns true if there were any.
    public bool ClearManualSettings()
    {
        bool had = false;
        foreach (var ch in Channels)
        {
            int c = ch.Channel;
            if (ChannelMixer.HasInstruments(c)) { ChannelMixer.ClearOverride(null, c, true); had = true; }
            if (ChannelMixer.RhythmOverride[c] >= 0) { ChannelMixer.ClearRhythmOverride(null, c); had = true; }
            for (int k = 0; k < ControllerCount; k++)
                if (ChannelMixer.IsFixed(k, c)) { ChannelMixer.ClearController(null, k, c); had = true; }
            if (ChannelMixer.Muted[c]) { SetMute(c, false, false); had = true; }
        }
        // The mutes of the rows of port B: the row only (the player of the next track takes it, see RefreshOtherPorts).
        foreach (var ch in OtherChannels)
            if (ch.IsMuted) { Update(ch, () => ch.IsMuted = false); had = true; }
        UpdateSolo();
        had |= PortInstruments.Clear();   // the instruments, fixed values and drum parts of the rows of port B
        had |= PortControllers.Clear();
        had |= PortRhythm.Clear();
        return had;
    }
}
