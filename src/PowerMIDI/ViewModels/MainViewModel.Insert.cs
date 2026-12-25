using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using PowerMIDI.Core;

namespace PowerMIDI.ViewModels;

// Append / Replace of the Event Editor. First click: the settings in blue so far (blue values, forced mode) are written
// in the whole track (WriteSettingsInTrack), so that nothing is blue. The settings are then changed in the Mixer and
// Effects tabs (heard right away). Second click: those settings (Mixer: drum parts, instruments, controllers; Effects
// tab: every settings module) are written as events at the event selected (Append: after it; Replace: instead of the
// selected events); a file played on several MIDI ports: those of the ports other than the one of its track, in tracks
// of their port (see WriteFixed). They go into the copy of the track the Event Editor changes (MainViewModel.Events.cs:
// undo, saved by "Save MIDI file…"); the settings written become free again: the file's values, now set by these events.
public sealed partial class MainViewModel
{
    TempoMap tempoMap;   // tempo map of the current track

    long CurrentTick() => playback != null ? ((MidiTimeSpan)playback.GetCurrentTime<MidiTimeSpan>()).TimeSpan : 0;

    // The track to play: the file, with the changes of the Event Editor (Append / Replace included) if it is the one
    // they belong to.
    MidiFile ReadTrackFile(string path) =>
        path == settingsFile && editedFile != null ? editedFile.Clone() : MidiTools.ReadFile(path);

    // Writes the settings in blue as events of a track at a position: after the event at index (-1: before the events
    // there), or, with replaced, instead of those events (at the place of the event at index, one of them). A file played
    // on several MIDI ports: there, those of the rows of the port of that track (A1-A16 and the effects, or B1-B16); those
    // of the other rows at the same position, each channel in a track of its port (as the Append of the Mixer: a setting
    // of port A in a track of port B would act on port B); nothing of the port of the track: the events replaced stay.
    // Returns what was written (null: nothing in blue). Playback stays where it is.
    public string WriteFixed(int track, int index, long tick, IReadOnlyList<(int Track, int Index)> replaced)
    {
        if (EditBlocked != null) return null;
        var (tagged, description) = BuildInsertion();
        var (portEvents, portTexts) = BuildPortInsertion();
        if (tagged.Count == 0 && portEvents.Count == 0) return null;
        // The controllers written: those whose fixed value is heard here (see BuildInsertion).
        var written = ActiveControllers();
        // The rows of port B written: back to the file's values now, by the player that has them (see FinishMixerAppend).
        ClearPortSettings(false);
        bool onPorts = playedOnPorts;
        long position = CurrentTick();
        bool wasPlaying = state == "playing";
        var all = tagged.Select(e => (Port: 0, e.Channel, e.Event)).Concat(portEvents).ToList();
        // Selected: the last event written at the place chosen.
        Edit(file => MidiEventEdits.InsertSettings(file, track, index, tick, all, replaced, onPorts), position, false);
        // The file's values as they are now at the position (with the events written), sent as the settings are freed.
        RebuildFileState(editedFile, position, CurrentStandard);
        ClearWrittenSettings(written);
        Mixer.Refresh();
        Effects.Refresh();
        if (wasPlaying) { playback.Start(); SetState("playing"); UpdateNumbers(); }
        return string.Join(" · ", new[] { description }.Concat(portTexts).Where(s => s != ""));
    }

    // The settings of the whole track (blue values, forced mode) become events of its copy, as the save writes them
    // (Event Editor: one change, undone with Ctrl+Z), at the same position, playing or not; they are cleared without
    // sending anything: the module already has them, and the track now contains them.
    public void WriteSettingsInTrack()
    {
        if (EditBlocked != null || !HasGlobalSettings()) return;
        long tick = CurrentTick();
        bool wasPlaying = state == "playing";
        var (channels, modules, forceMode) = SettingsToWrite();
        Edit(file => { WriteSettings(file, channels, modules, forceMode); return null; }, tick, false);
        var muted = (bool[])ChannelMixer.Muted.Clone();   // mutes are a listening aid, not settings: kept
        ClearManualSettings(edits: false);
        for (int c = 0; c < 16; c++) if (muted[c]) Mixer.SetMute(c, true, false);
        var std = MidiTools.GetStandard(editedFile);
        ChannelMixer.Mt32Mode = std == "MT-32";
        ChannelMixer.Gm2Mode = std == "GM2";
        ChannelMixer.XgMode = std == "XG";
        ChannelMixer.GsMode = std == "GS";
        ShowStandard(std);
        CurrentStandard = std;
        RebuildFileState(editedFile, tick, std);
        Mixer.Refresh();
        Effects.Refresh();
        if (wasPlaying) { playback.Start(); SetState("playing"); UpdateNumbers(); }
    }

    // Append / Replace cancelled: the settings in blue go back to the file's values (sent), those of the rows of port B too.
    public void DropFixed()
    {
        ClearWrittenSettings();
        ClearPortSettings(true);
        Mixer.Refresh();
        Effects.Refresh();
    }

    // Events of the settings in blue of the rows of the other MIDI ports (B1-B16, see OtherPortsPlayer), as BuildInsertion:
    // per channel the instrument chosen for the passage played, then the controllers whose fixed value is heard here.
    // Port: the one of the event, to write it in a track of that port; texts: "ch B3: …".
    (List<(int Port, int Channel, MidiEvent Event)> Events, List<string> Texts) BuildPortInsertion()
    {
        var events = new List<(int Port, int Channel, MidiEvent Event)>();
        var texts = new List<string>();
        if (!playedOnPorts || otherPorts is not { } player) return (events, texts);
        static ControlChangeEvent Cc(int c, int number, int value) =>
            new((SevenBitNumber)(byte)number, (SevenBitNumber)(byte)value) { Channel = (FourBitNumber)(byte)c };
        for (int port = 1; port < OtherPortsPlayer.Ports; port++)
            for (int c = 0; c < 16; c++)
            {
                var parts = new List<string>();
                // The drum part first (it sets the instrument of the channel back), as for the first port.
                if (PortRhythm.Of(port, c) is int rhythm)
                {
                    events.Add((port, c, ChannelMixer.RhythmPartEvent(c, rhythm)));
                    parts.Add(rhythm > 0 ? "drum kit" : "normal part");
                }
                if (PortInstruments.Of(port, c, player.Passage(port, c)) is var (msb, lsb, program))
                {
                    events.Add((port, c, Cc(c, 0, msb)));
                    events.Add((port, c, Cc(c, 32, lsb)));
                    events.Add((port, c, new ProgramChangeEvent((SevenBitNumber)(byte)program) { Channel = (FourBitNumber)(byte)c }));
                    parts.Add(Mixer.OtherInstrumentName(port, c));
                }
                for (int k = 0; k < MixerViewModel.ControllerCount; k++)
                {
                    if (!player.IsFixedActive(port, c, k) || PortControllers.Of(port, c, k) is not { } f) continue;
                    events.Add((port, c, Cc(c, ChannelMixer.ControllerNumbers[k], f.Value)));
                    if (k == ChannelMixer.PortamentoTime) events.Add((port, c, Cc(c, ChannelMixer.PortamentoSwitch, ChannelMixer.PortamentoSwitchFor(f.Value))));
                    parts.Add($"{MixerViewModel.ControllerNames[k]} {MixerViewModel.FormatControllerValue(k, f.Value)}");
                }
                if (parts.Count > 0) texts.Add($"ch {(char)('A' + port)}{c + 1}: {string.Join(", ", parts)}");
            }
        return (events, texts);
    }

    // The settings of the rows of port B back to the file's values, sent by the player of the other ports (stores cleared
    // without it): the drum parts and instruments chosen (all passages, as ClearWrittenSettings), the fixed values heard
    // at the position (those written by BuildPortInsertion; all: every fixed value, an Append / Replace cancelled).
    void ClearPortSettings(bool all)
    {
        var player = otherPorts;
        foreach (var (port, c, _) in PortRhythm.All())
            if (player != null) player.ClearRhythm(port, c);
            else PortRhythm.Remove(port, c);
        foreach (var (port, c) in PortInstruments.All().Select(x => (x.Port, x.Channel)).Distinct().ToList())
            if (player != null) player.ClearInstrument(port, c, true);
            else PortInstruments.Remove(port, c, InstrumentPassages.First, true);
        foreach (var f in PortControllers.All())
            if (player == null) PortControllers.Remove(f.Port, f.Channel, f.K);
            else if (all || player.IsFixedActive(f.Port, f.Channel, f.K)) player.ClearController(f.Port, f.Channel, f.K);
    }

    // Controllers whose fixed value replaces the file's at the position (not those fixed until a first change already
    // passed: not heard there).
    static List<(int K, int Channel)> ActiveControllers() =>
        Enumerable.Range(0, 16).SelectMany(c => Enumerable.Range(0, MixerViewModel.ControllerCount)
                                                          .Where(k => ChannelMixer.IsActive(k, c)).Select(k => (k, c))).ToList();

    // The settings written (see BuildInsertion) go back to the file's values, sent to the module. controllers: the
    // controllers written (the others keep their value for their first passage); null: all (Append / Replace cancelled).
    void ClearWrittenSettings(List<(int K, int Channel)> controllers = null)
    {
        for (int c = 0; c < 16; c++)
        {
            if (ChannelMixer.RhythmOverride[c] >= 0) ChannelMixer.ClearRhythmOverride(output, c);
            // All passages: the first click wrote the earlier choices in the track (the passages may have moved since).
            if (ChannelMixer.HasInstruments(c)) ChannelMixer.ClearOverride(output, c, true);
            for (int k = 0; k < MixerViewModel.ControllerCount; k++)
                if (ChannelMixer.IsFixed(k, c) && (controllers == null || controllers.Contains((k, c)))) ChannelMixer.ClearController(output, k, c);
        }
        foreach (var m in ModuleSettings.All)
            if (m.HasFixed) m.ClearAll(m.IsActive() ? output : null);
    }

    // The saved file (track + its settings, now written in it) replaces the current track in the playlist and in
    // the playback, paused at the same position. The manual settings are cleared without sending anything: the
    // module already has them, and the file now contains them.
    void SwitchToSavedFile(string target)
    {
        long tick = CurrentTick();
        if (playback != null) { playback.Stop(); ReleaseNotes(); playback.Dispose(); playback = null; }

        var midi = MidiTools.ReadFile(target);
        var item = new PlaylistItem
        {
            Name = Path.GetFileName(target), Path = Path.GetFullPath(target),
            Standard = MidiTools.GetStandard(midi), Duration = MidiTools.FormatTime(MidiTools.GetDuration(midi)),
        };
        int index = current != null ? Playlist.IndexOf(current) : -1;
        if (index >= 0) Playlist[index] = item; else Playlist.Add(item);
        current = item;

        var muted = (bool[])ChannelMixer.Muted.Clone();   // mutes are a listening aid, not saved: kept
        var otherMuted = Mixer.OtherChannels.Where(r => r.IsMuted).ToList();   // those of the rows of port B too
        ClearManualSettings();   // forced mode included: back to Auto, the saved file starts with that mode's reset
        for (int c = 0; c < 16; c++) if (muted[c]) Mixer.SetMute(c, true, false);
        foreach (var row in otherMuted) Mixer.SetOtherPortMute(row, true);
        savedSignature = "";
        lastSavedTarget = item.Path;   // a file saved by PowerMIDI: the next saves go to it without asking
        settingsFile = item.Path;

        var std = item.Standard;
        ChannelMixer.ForceMode = false;
        ChannelMixer.Mt32Mode = std == "MT-32";
        ChannelMixer.Gm2Mode = std == "GM2";
        ChannelMixer.XgMode = std == "XG";
        ChannelMixer.GsMode = std == "GS";
        ChannelMixer.DropManufacturers = Array.Empty<int>();
        ShowStandard(std);
        ShowTrackInfo(midi, item, std);
        RebuildFileState(midi, tick, std);

        CreatePlayback(midi);
        var at = TickToTime(tick);
        PlaceInLoop(tick);
        playback.MoveToTime(new MetricTimeSpan(at));
        ApplyMixerState();   // e.g. the volume of channels that were muted
        SetPosition(at.TotalSeconds);
        TimeText = $"{MidiTools.FormatTime(at)} / {durationText}";
        SetState("paused");
        SelectedTrack = item;
        UpdateNumbers();
        Mixer.Refresh();
        Effects.Refresh();
    }

    // Values "from the file" as they are at a position: the file's events before it go through the mixer, without
    // sending anything (the module is already in that state). A file whose other MIDI ports the SoundFont engine plays
    // apart (see CreatePlayback): the first port only.
    void RebuildFileState(MidiFile midi, long tick, string std)
    {
        if (output is SoundFontOutput && MidiPorts.HasOtherPorts(midi)) midi = MidiPorts.Split(midi).Main;
        var device = ChannelMixer.Device;
        ChannelMixer.Device = null;   // nothing resent after the resets of the file
        try
        {
            ChannelMixer.ResetChannelState(std == "XG");
            foreach (var t in midi.GetTimedEvents())
            {
                if (t.Time >= tick) break;   // the events at the position are played when playback resumes
                if (t.Event is NoteOnEvent on) ChannelMixer.Used[on.Channel] = true;
                else if (t.Event is not NoteOffEvent) ChannelMixer.Callback(t.Event, t.Time, TimeSpan.Zero);
            }
        }
        finally { ChannelMixer.Device = device; }
    }

    // Rebuilds the playback (the track, with its changes) at a tick, playing or not.
    void ReloadPlayback(long tick, bool play)
    {
        if (current == null) return;
        if (playback != null) { playback.Stop(); ReleaseNotes(); playback.Dispose(); playback = null; }
        CreatePlayback(ReadTrackFile(current.Path));
        var at = TickToTime(tick);
        PlaceInLoop(tick);
        playback.MoveToTime(new MetricTimeSpan(at));
        ChaseState(tick);   // the channels as the changed track has them there
        SetPosition(at.TotalSeconds);
        TimeText = $"{MidiTools.FormatTime(at)} / {durationText}";
        if (play) { playback.Start(); SetState("playing"); }
        else SetState("paused");
        UpdateNumbers();
    }

    TimeSpan TickToTime(long tick) => TimeConverter.ConvertTo<MetricTimeSpan>(tick, tempoMap);

    // Events of the settings in blue, with their description. Order: per channel the drum part, the instrument, the
    // controllers; then the effects, module by module (effect types before their parameters, part modes before drum
    // setups), those of the mode of the track. Channel: the one of the event (-1: an effect, not one of a channel).
    (List<(int Channel, MidiEvent Event)> Events, string Description) BuildInsertion()
    {
        var events = new List<(int Channel, MidiEvent Event)>();
        var texts = new List<string>();
        for (int c = 0; c < 16; c++)
        {
            var parts = new List<string>();
            int rhythm = ChannelMixer.RhythmOverride[c];
            if (rhythm >= 0)
            {
                events.Add((c, ChannelMixer.RhythmPartEvent(c, rhythm)));
                parts.Add(rhythm == 0 ? "normal part" : $"drum part {rhythm}");
            }
            if (rhythm >= 0 || ChannelMixer.Override[c])
            {
                // After a drum part change, the module reads the program again: the instrument is always written.
                var (msb, lsb, program) = ChannelMixer.Override[c]
                    ? (ChannelMixer.OverrideMsb[c], ChannelMixer.OverrideLsb[c], ChannelMixer.OverrideProgram[c])
                    : (ChannelMixer.BankMsb[c], ChannelMixer.BankLsb[c], ChannelMixer.Program[c]);
                events.Add((c, new ControlChangeEvent((SevenBitNumber)0, (SevenBitNumber)msb) { Channel = (FourBitNumber)c }));
                events.Add((c, new ControlChangeEvent((SevenBitNumber)32, (SevenBitNumber)lsb) { Channel = (FourBitNumber)c }));
                events.Add((c, new ProgramChangeEvent((SevenBitNumber)program) { Channel = (FourBitNumber)c }));
                if (ChannelMixer.Override[c]) parts.Add(Mixer.InstrumentName(c, msb, lsb, program));
            }
            for (int k = 0; k < MixerViewModel.ControllerCount; k++)
            {
                if (!ChannelMixer.IsActive(k, c)) continue;   // fixed until a first change already passed: not heard here
                int v = ChannelMixer.FixedValue(k, c);
                events.Add((c, new ControlChangeEvent((SevenBitNumber)ChannelMixer.ControllerNumbers[k], (SevenBitNumber)v) { Channel = (FourBitNumber)c }));
                if (k == ChannelMixer.PortamentoTime)   // heard only with the portamento on (off at 0)
                    events.Add((c, new ControlChangeEvent((SevenBitNumber)ChannelMixer.PortamentoSwitch, (SevenBitNumber)ChannelMixer.PortamentoSwitchFor(v)) { Channel = (FourBitNumber)c }));
                parts.Add($"{MixerViewModel.ControllerNames[k]} {MixerViewModel.FormatControllerValue(k, v)}");
            }
            if (parts.Count > 0) texts.Add($"ch {c + 1}: {string.Join(", ", parts)}");
        }
        foreach (var m in ModuleSettings.All.Where(m => m.Standard == null || m.Standard == Mixer.Standard))   // as the save
            foreach (var (key, v) in m.Fixed())
            {
                events.AddRange(m.Events(key, v).Select(e => (-1, e)));
                texts.Add(m.Describe(key, v));
            }
        return (events, string.Join(" · ", texts));
    }
}
