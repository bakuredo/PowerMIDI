using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace PowerMIDI.Core;

// Tracker modules (.mod, .xm, .s3m, .it, .umx) played as MIDI files with the SoundFont engine: Falcosoft's mod2midi
// (mod2midi.exe, in the program's folder; not shipped with PowerMIDI) converts a module into a MIDI file and a SoundFont
// of its samples, of the same name (the engine finds it so, see SoundFontFinder). The conversions go to the cache folder
// of the program's folder, one subfolder per module (its file name and a hash of its full path: two modules of the same
// name elsewhere do not share it), used while the module is not newer, and deleted when PowerMIDI closes (ClearCache;
// Save MIDI file keeps a copy of the SoundFont next to the saved file).
// Command line: mod2midi <source file> <destination folder> <use drum channel> <by inst> <by track>, here 1 0 0:
// - drum channel 1: the 10th channel of each port plays the module too (a melodic sound through the copy of each
//   instrument in bank 128), so that a module of 32 channels fits ports A and B (0 leaves the 10th channels out, and
//   the last channels go to a third port, which the Mixer does not show). With more than 128 instruments, mod2midi
//   leaves the 10th channels out anyway (same file with 0 and 1: music.xm, 206 instruments);
// - one track per channel of the module (by inst and by track 0).
// Measured on an XM of 32 channels (Congo Nights): 0.4 s, a MIDI file of 795 KB and a SoundFont of 2.9 MB.
public static class ModuleConverter
{
    public static readonly string[] Extensions = { ".mod", ".xm", ".s3m", ".it", ".umx" };
    public const string ExeName = "mod2midi.exe";
    public const string FolderName = "cache";
    const int Timeout = 120_000;   // ms: a complex module can take long (Falcosoft's notes), not forever

    public static bool IsModule(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // Format of a module for the playlist: its extension ("XM").
    public static string Format(string module) => Path.GetExtension(module).TrimStart('.').ToUpperInvariant();

    public static string ExePath(string baseDir) => Path.Combine(baseDir, ExeName);
    public static bool IsAvailable(string baseDir) => File.Exists(ExePath(baseDir));

    // Folder of the conversion of a module: cache\<file name>-<8 hexadecimal digits of the hash of its full path>.
    public static string FolderOf(string module, string baseDir)
    {
        var full = Path.GetFullPath(module);
        var hash = System.Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..8];
        return Path.Combine(baseDir, FolderName, $"{Path.GetFileName(full)}-{hash}");
    }

    // Name the conversion is made under: the module's, its characters outside ASCII replaced by "_" (mod2midi, an old
    // program, may not read them in a path; such a module is copied under this name first, see Convert).
    static string SafeName(string module) =>
        new(Path.GetFileNameWithoutExtension(module).Select(ch => ch < 128 ? ch : '_').ToArray());

    // Deletes the conversions (PowerMIDI closing): the subfolders of the cache folder named as FolderOf makes them (any
    // other file there is left), then the folder if nothing is left in it. A file still in use stays (next time).
    // Read-only folders and files lose that attribute first: Windows does not delete them otherwise, and OneDrive marks
    // the folders it syncs so (seen 2026-12-02: PowerMIDI run from a OneDrive folder, an empty conversion folder left).
    public static void ClearCache(string baseDir)
    {
        var cache = Path.Combine(baseDir, FolderName);
        if (!Directory.Exists(cache)) return;
        foreach (var folder in Directory.EnumerateDirectories(cache).Where(f => ConversionFolder.IsMatch(Path.GetFileName(f))).ToList())
            try { Writable(folder); Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        try { if (!Directory.EnumerateFileSystemEntries(cache).Any()) { Writable(cache); Directory.Delete(cache); } }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // A folder and everything in it without the read-only attribute.
    static void Writable(string folder)
    {
        var root = new DirectoryInfo(folder);
        foreach (var entry in root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Append(root))
            if ((entry.Attributes & FileAttributes.ReadOnly) != 0) entry.Attributes &= ~FileAttributes.ReadOnly;
    }

    static readonly System.Text.RegularExpressions.Regex ConversionFolder = new(@"-[0-9A-F]{8}$");

    // MIDI file of the conversion of a module (the SoundFont: the same name, .sf2).
    public static string MidiOf(string module, string baseDir) => Path.Combine(FolderOf(module, baseDir), SafeName(module) + ".mid");

    // The conversion, if made since the module last changed; otherwise null.
    public static string Cached(string module, string baseDir)
    {
        var midi = MidiOf(module, baseDir);
        return File.Exists(midi) && File.Exists(module) && File.GetLastWriteTimeUtc(midi) >= File.GetLastWriteTimeUtc(module) ? midi : null;
    }

    // Converts a module (unless its conversion is up to date); returns the MIDI file. Errors: no mod2midi, the module
    // missing, no MIDI file made, too long.
    public static string Convert(string module, string baseDir)
    {
        if (Cached(module, baseDir) is { } done) return done;
        var exe = ExePath(baseDir);
        if (!File.Exists(exe)) throw new FileNotFoundException($"{ExeName} not found next to PowerMIDI.exe (needed for module files).");
        if (!File.Exists(module)) throw new FileNotFoundException($"Module not found: {module}");
        var folder = FolderOf(module, baseDir);
        Directory.CreateDirectory(folder);
        var midi = MidiOf(module, baseDir);
        // The previous conversion removed first: a failed one is not taken for done.
        foreach (var old in new[] { midi, Path.ChangeExtension(midi, ".sf2") }) if (File.Exists(old)) File.Delete(old);
        var name = Path.GetFileNameWithoutExtension(module);
        var source = SafeName(module) == name ? Path.GetFullPath(module) : Path.Combine(folder, SafeName(module) + Path.GetExtension(module));
        if (source != Path.GetFullPath(module)) File.Copy(module, source, true);
        try
        {
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in new[] { source, folder, "1", "0", "0" }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"{ExeName} could not be started.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Timeout))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                throw new TimeoutException($"{ExeName}: conversion longer than {Timeout / 1000} s, stopped.");
            }
            if (!File.Exists(midi))
            {
                var said = $"{output.Result}\n{error.Result}".Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
                throw new InvalidDataException($"{ExeName} made no MIDI file" + (said != null ? $" ({said})" : "") + ".");
            }
            FixBanks(midi);
            return midi;
        }
        finally
        {
            if (source != Path.GetFullPath(module) && File.Exists(source)) File.Delete(source);
        }
    }

    // ---------- Banks ----------
    // mod2midi numbers the banks from 1 in its MIDI file and from 0 in its SoundFont: instrument n is asked for as bank
    // n / 128 + 1 and is in bank n / 128. Up to 128 instruments, bank 1 is not in the SoundFont and the engine plays bank 0
    // instead: the right sound. With more, bank 1 is there (the instruments from 128 on): all the instruments were wrong
    // (music.xm "Flying On Water": 206 instruments, bank 2 asked for those of bank 1). The banks of the MIDI file are
    // therefore lowered by 1. A SoundFont that cannot be read: the file is left as it is.
    static void FixBanks(string midi)
    {
        var soundFont = Path.ChangeExtension(midi, ".sf2");
        if (!File.Exists(soundFont)) return;
        List<(int Bank, int Program)> presets;
        try { presets = SoundFontInfo.Read(soundFont).PresetList.Select(p => (p.Bank, p.Program)).ToList(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return; }
        var file = MidiTools.ReadFile(midi);
        if (FixBanks(file, presets)) MidiTools.WriteFile(file, midi);
    }

    // Lowers the banks (CC0) of a file by 1 if more of the instruments it asks for are then in the SoundFont; true if
    // done. The drum channel is not looked at: it plays bank 128 whatever its bank select.
    public static bool FixBanks(MidiFile file, IEnumerable<(int Bank, int Program)> presets)
    {
        var present = presets.ToHashSet();
        var asked = new HashSet<(int Bank, int Program)>();
        foreach (var chunk in file.GetTrackChunks())
        {
            var bank = new int[16];
            foreach (var e in chunk.Events.OfType<ChannelEvent>().Where(e => e.Channel != 9))
                if (e is ControlChangeEvent cc && cc.ControlNumber == 0) bank[cc.Channel] = cc.ControlValue;
                else if (e is ProgramChangeEvent pc) asked.Add((bank[pc.Channel], pc.ProgramNumber));
        }
        if (asked.Count(x => present.Contains((x.Bank - 1, x.Program))) <= asked.Count(present.Contains)) return false;
        foreach (var cc in file.GetTrackChunks().SelectMany(c => c.Events).OfType<ControlChangeEvent>())
            if (cc.ControlNumber == 0 && cc.ControlValue > 0) cc.ControlValue = (SevenBitNumber)(cc.ControlValue - 1);
        return true;
    }
}
