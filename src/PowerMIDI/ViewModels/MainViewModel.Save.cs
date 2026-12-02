using Melanchall.DryWetMidi.Core;
using PowerMIDI.Core;

namespace PowerMIDI.ViewModels;

// Saving the current track with the manual settings, and the prompt before losing them.
public sealed partial class MainViewModel
{
    string savedSignature = "";   // fingerprint of the settings at the last save (see GetSettingsSignature)
    // File PowerMIDI already saved the current track to (or the track itself, when it is such a file: see
    // SwitchToSavedFile): the next saves go there without asking. Null: none yet, the save asks where.
    string lastSavedTarget;

    static bool SamePath(string a, string b) =>
        a != null && b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    // Two files of the same bytes (a SoundFont of a module already saved next to the file).
    static bool SameContent(string a, string b) =>
        new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

    // Saves the current track with the chosen instruments, fixed controllers and effects, and the forced mode.
    // On each modified channel, the bank selects / Program Changes of each passage with an instrument chosen, and
    // every event of a fixed controller in the file, are replaced by the choice.
    // Returns true if the file was written. The source file is the one the settings apply to
    // (even if it was removed from the playlist in the meantime).
    // The file is chosen the first time; afterwards it is saved again to the same file, unless ask is true
    // (right click on the button: the dialog again, and a copy of the track even with nothing changed).
    // reload: the saved file replaces the track being played (its settings are now in it); false when
    // the track is being left anyway.
    bool SaveModifiedMidi(bool ask = false, bool reload = true)
    {
        var source = settingsFile ?? current?.Path;
        if (source == null) { Status = "No current track to save."; return false; }
        var (channels, modules, forceMode) = SettingsToWrite();
        // A module (its conversion played, see ModuleConverter): worth saving as it is (its MIDI file and SoundFont).
        var module = current is { Module: { } m } && SamePath(source, current.Path) ? m : null;
        // Nothing changed: saved only with the right click (a copy of the track, e.g. a file of the Library tab, with
        // its .syx file in it), or for a module.
        bool unchanged = channels.Count == 0 && forceMode == null && modules.Count == 0 && editedFile == null && !HasPortSettings;
        if (unchanged && !ask && module == null)
        {
            view.ShowMessage("No instrument, setting or effect has been changed.\nRight click: save copy of track anyway.");
            return false;
        }
        // Saving with the button: playback paused, where it is (it stays paused after the save).
        if (reload && playback != null && playback.IsRunning) { PausePlayback(); UpdateNumbers(); }

        // Suggested: the folder and name of the last save, otherwise of the track itself (as a .mid; the dialog asks
        // before replacing an existing file); a file of the Library tab (in its cache): the last folder files were added
        // from, rather than the cache; a module: its own, rather than the folder of its conversion (ModuleConverter).
        var suggested = lastSavedTarget ?? module ?? source;
        var folder = lastSavedTarget == null && current?.Library != null && Directory.Exists(lastFolder) ? lastFolder : Path.GetDirectoryName(suggested);
        var target = !ask && lastSavedTarget != null ? lastSavedTarget
                   : view.PickSaveFile(folder, Path.GetFileNameWithoutExtension(suggested) + ".mid");
        if (target == null) return false;

        // A module: the SoundFont of its conversion is saved too, next to the file and of its name (the file finds it
        // so once the cache of the conversions is emptied, see ModuleConverter). Another SoundFont of that name there is
        // replaced only if the user agrees (no: kept; cancel: nothing saved).
        var moduleSoundFont = module != null ? Path.ChangeExtension(source, ".sf2") : null;
        string soundFontCopy = null;
        bool otherKept = false;
        if (moduleSoundFont != null && File.Exists(moduleSoundFont))
        {
            var copy = Path.ChangeExtension(target, ".sf2");
            if (File.Exists(copy) && !SamePath(copy, moduleSoundFont) && !SameContent(copy, moduleSoundFont))
            {
                var answer = view.AskYesNoCancel($"{Path.GetFileName(copy)} already exists next to file.\nReplace it with SoundFont of module?");
                if (answer == null) return false;
                if (answer == true) soundFontCopy = copy; else otherKept = true;
            }
            else soundFontCopy = copy;
        }

        // Re-read from disk, or the copy changed in the Event Editor: the original file is never modified in memory or
        // during playback.
        var midi = editedFile?.Clone() ?? MidiTools.ReadFile(source);
        var report = new List<string>();
        if (editedFile != null) report.Add("events changed in Event Editor (and written with Append / Replace)");
        // Unchanged: the copy has the SysEx of the .syx file of the track, if it was added (see MidiTools.ReadFile).
        if (unchanged) report.Add(module != null ? $"{ModuleConverter.Format(module)} module converted to MIDI, no change"
                                  : MidiTools.AddedSyxFile(source) is { } syx ? $"copy of track with {Path.GetFileName(syx)} file" : "copy of track, no change");
        else report.AddRange(WriteSettings(midi, channels, modules, forceMode));
        // The SoundFont of a module first: the tag below names it by its name alone once it is next to the file.
        if (soundFontCopy != null && !SamePath(soundFontCopy, moduleSoundFont))
        {
            File.Copy(moduleSoundFont, soundFontCopy, true);
            report.Add($"SoundFont of module saved: {Path.GetFileName(soundFontCopy)}");
        }
        if (otherKept) report.Add($"{Path.GetFileName(Path.ChangeExtension(target, ".sf2"))} kept (SoundFont of module not saved)");
        // SF2 mode: the SoundFont the track is played with, named in the file (SF_BANK tag, unless not written: SoundFonts
        // tab); its name alone when the saved file finds it so (see SoundFontFinder.TagFor). The SoundFont of a module:
        // its copy saved with the file (another one kept there instead: no tag, the file finds that one by its name).
        if (IsSoundFontEngine && SoundFonts.WriteTag && current != null && SamePath(source, current.Path) && engineSoundFont?.Path is { } soundFont)
        {
            var named = moduleSoundFont != null && SamePath(soundFont, moduleSoundFont) ? soundFontCopy : soundFont;
            var value = named != null ? SoundFontFinder.TagFor(named, target, SoundFonts.Folder) : null;
            if (value != null && SoundFontFinder.WriteTag(midi, value)) report.Add($"{SoundFontFinder.Tag}={value} tag written");
        }
        MidiTools.WriteFile(midi, target);

        savedSignature = GetSettingsSignature();
        lastSavedTarget = target;
        // Settings of the track being played, saved over it or to another file: its settings and changed events are now
        // in that file, which replaces it in the playlist and the playback (the original stays on disk), with nothing
        // pending: otherwise the settings would stay in blue, and the next save would write them again (or twice, over
        // the same file). Not for a copy of the track with nothing changed: nothing is pending.
        if (reload && !unchanged && current != null && SamePath(source, current.Path)) SwitchToSavedFile(target);
        Status = $"Saved: {target}";
        view.ShowMessage($"File saved:\n{target}\n\n{string.Join("\n", report.Where(s => !string.IsNullOrEmpty(s)))}");
        return true;
    }

    // Writes the settings in a file: on each modified channel, the bank selects / Program Changes of the passages with
    // an instrument chosen, and every event of a fixed controller, are replaced by the choice; the modules of the Effects
    // tab; the forced mode. Returns the report.
    List<string> WriteSettings(MidiFile midi, List<int> channels, List<SettingsModule> modules, string forceMode)
    {
        int controllers = MixerViewModel.ControllerCount;
        var instruments = ChannelMixer.Instruments().Where(x => channels.Contains(x.Channel)).ToList();
        var rhythm = Enumerable.Range(0, 16).Select(c => ChannelMixer.RhythmOverride[c]).ToArray();   // -1 = the file's
        // Fixed values per controller: arrays [controller][channel].
        var applyCc = new bool[controllers][];
        var ccValues = new int[controllers][];
        var wholeTrack = new bool[controllers][];   // otherwise until the first change of the controller (ControllerPassages)
        for (int k = 0; k < controllers; k++) { applyCc[k] = new bool[16]; ccValues[k] = new int[16]; wholeTrack[k] = new bool[16]; }
        foreach (int c in channels)
        {
            for (int k = 0; k < controllers; k++)
            {
                applyCc[k][c] = ChannelMixer.IsFixed(k, c);
                ccValues[k][c] = ChannelMixer.FixedValue(k, c);
                wholeTrack[k][c] = ChannelMixer.CcWholeTrack[k, c];
            }
        }

        var report = new List<string>();
        if (playedOnPorts)
        {
            // A file played on several MIDI ports: the settings of rows A1-A16 in the tracks of the first port, those of
            // rows B1-B16 (instruments, fixed values, drum parts) in the tracks of their port (their other SysEx are left
            // as they are).
            report.Add(MidiFileEditor.ApplyChanges(midi, instruments, applyCc, ccValues, rhythm, !ChannelMixer.ForceMode, wholeTrack,
                                                   MidiPorts.TracksOf(midi, 0), "A"));
            var portInstruments = PortInstruments.All();
            var portControllers = PortControllers.All();
            var portRhythm = PortRhythm.All();
            foreach (int port in portInstruments.Select(x => x.Port).Concat(portControllers.Select(x => x.Port)).Concat(portRhythm.Select(x => x.Port)).Distinct().Order())
            {
                var portCc = Enumerable.Range(0, controllers).Select(_ => new bool[16]).ToArray();
                var portValues = Enumerable.Range(0, controllers).Select(_ => new int[16]).ToArray();
                var portWhole = Enumerable.Range(0, controllers).Select(_ => new bool[16]).ToArray();
                foreach (var f in portControllers.Where(x => x.Port == port))
                    (portCc[f.K][f.Channel], portValues[f.K][f.Channel], portWhole[f.K][f.Channel]) = (true, f.Value, f.WholeTrack);
                var parts = Enumerable.Repeat(-1, 16).ToArray();   // drum parts chosen (-1: the file's)
                foreach (var r in portRhythm.Where(x => x.Port == port)) parts[r.Channel] = r.Value;
                report.Add(MidiFileEditor.ApplyChanges(midi, portInstruments.Where(x => x.Port == port).Select(x => (x.Channel, x.Passage, x.Msb, x.Lsb, x.Program)),
                                                       portCc, portValues, parts, !ChannelMixer.ForceMode, portWhole,
                                                       MidiPorts.TracksOf(midi, port), ((char)('A' + port)).ToString(), changeSysEx: false));
            }
        }
        else report.Add(MidiFileEditor.ApplyChanges(midi, instruments, applyCc, ccValues, rhythm, !ChannelMixer.ForceMode, wholeTrack));
        // Effects tab: effects, Part and Drums pages (the XG part modes and drum setups share one writer).
        foreach (var write in modules.Select(m => m.Write).Distinct()) report.Add(write(midi));
        // Forced mode: last, so that the new reset comes before all the settings inserted above.
        if (forceMode != null)
        {
            var reset = MidiTools.GetModeEvents(forceMode);
            // The SysEx of the other modes are removed (ignored during playback too): for GM / GM2, otherwise the
            // file would still be detected (and played) as GS / XG ("GM On followed by GS / XG SysEx").
            var drop = MidiTools.GetOtherModeManufacturers(forceMode);
            report.Add($"{MidiFileEditor.ForceReset(midi, reset, drop)} (mode {forceMode})");
        }
        return report;
    }

    // What the settings change: the channels with a choice in the Mixer tab, the modules of the mode of the track (Effects
    // tab: effects, Part and Drums pages) with fixed values, the forced mode (null: none).
    (List<int> Channels, List<SettingsModule> Modules, string ForceMode) SettingsToWrite()
    {
        var channels = Enumerable.Range(0, 16)
            .Where(c => ChannelMixer.HasInstruments(c) || ChannelMixer.RhythmOverride[c] >= 0 ||
                        Enumerable.Range(0, MixerViewModel.ControllerCount).Any(k => ChannelMixer.IsFixed(k, c))).ToList();
        var modules = ModuleSettings.All.Where(m => (m.Standard == null || m.Standard == Mixer.Standard) && m.HasFixed).ToList();
        return (channels, modules, isForced ? selectedMode : null);
    }

    // Instruments chosen and values fixed on the rows of the other MIDI ports (B1-B16), saved with the track played on its
    // ports.
    bool HasPortSettings => playedOnPorts && (PortInstruments.All().Count > 0 || PortControllers.All().Count > 0 || PortRhythm.All().Count > 0);

    // Settings applied to the whole track (fixed values in blue, forced mode), as opposed to the changes of the events.
    bool HasGlobalSettings() => GetSettingsSignature(false) != "";

    // Fingerprint of the savable settings (chosen instruments, fixed values, forced mode, and the changes of the events
    // unless withEdits is false); empty if there are none.
    string GetSettingsSignature(bool withEdits = true)
    {
        var parts = new List<string>();
        foreach (var (c, passage, msb, lsb, program) in ChannelMixer.Instruments()) parts.Add($"i{c}@{passage}={msb}/{lsb}/{program}");
        if (playedOnPorts)
        {
            foreach (var (port, c, passage, msb, lsb, program) in PortInstruments.All()) parts.Add($"i{port}:{c}@{passage}={msb}/{lsb}/{program}");
            foreach (var (port, c, k, value, whole) in PortControllers.All()) parts.Add($"c{port}:{k}/{c}={value}{(whole ? "w" : "")}");
            foreach (var (port, c, value) in PortRhythm.All()) parts.Add($"r{port}:{c}={value}");
        }
        for (int c = 0; c < 16; c++)
        {
            if (ChannelMixer.RhythmOverride[c] >= 0) parts.Add($"r{c}={ChannelMixer.RhythmOverride[c]}");
            for (int k = 0; k < MixerViewModel.ControllerCount; k++)
                if (ChannelMixer.IsFixed(k, c)) parts.Add($"c{k}/{c}={ChannelMixer.FixedValue(k, c)}{(ChannelMixer.CcWholeTrack[k, c] ? "w" : "")}");
        }
        foreach (var m in ModuleSettings.All)
            foreach (var (key, v) in m.Fixed()) parts.Add($"{m.Name}{key.A}/{key.B}/{key.C}={v}");
        if (isForced) parts.Add($"mode={selectedMode}");
        if (withEdits && editedFile != null) parts.Add($"edits={editVersion}");   // Event Editor (changes, Record)
        return string.Join(";", parts);
    }

    // Settings changed since the last save? (muted channels do not count: they are not saved in the file)
    bool HasUnsavedSettings()
    {
        var signature = GetSettingsSignature();
        return signature != "" && signature != savedSignature;
    }

    // Before leaving the current track's settings (another file, closing): if they have not been
    // saved, pauses playback and asks. Returns true to continue, false to stay.
    public bool ConfirmLeaveSettings()
    {
        // Empty playlist, or no track loaded: there is no file to save the settings to.
        if (Playlist.Count == 0 || settingsFile == null) return true;
        if (!HasUnsavedSettings()) return true;

        // Playback state: playing, paused, or finished (end of track reached).
        bool running = playback != null && playback.IsRunning;
        bool finished = playback != null && state == "playing" && !running;
        if (running) { PausePlayback(); UpdateNumbers(); }

        bool proceed;
        prompting = true;
        try
        {
            var answer = view.AskYesNoCancel(
                "Settings have not been saved. Do you want to save?");
            proceed = answer switch
            {
                true => SaveModifiedMidi(reload: false),
                false => true,
                null => false,
            };
        }
        finally { prompting = false; }

        if (!proceed)
        {
            // Staying: resume if playback was running; clean stop if the track had ended.
            if (running) { playback.Start(); SetState("playing"); UpdateNumbers(); }
            else if (finished) { StopTrack(); UpdateNumbers(); }
            Status = "Settings kept on this track.";
        }
        return proceed;
    }
}
