using PowerMIDI.Core;
using Xunit;

namespace PowerMIDI.Tests;

// Tracker modules converted by mod2midi (ModuleConverter): the files taken, where their conversions go, when one is up
// to date. mod2midi itself is not run here (it is not part of the repository).
public class ModuleConverterTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), $"powermidi-modules-{Guid.NewGuid():N}");

    public ModuleConverterTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    [Fact]
    public void ModulesAreTakenByTheirExtension()
    {
        Assert.True(ModuleConverter.IsModule(@"C:\mods\Congo Nights.XM"));
        Assert.True(ModuleConverter.IsModule("song.it"));
        Assert.False(ModuleConverter.IsModule("song.mid"));
        Assert.Equal("XM", ModuleConverter.Format(@"C:\mods\Congo Nights.xm"));
        Assert.Equal("MOD", ModuleConverter.Format("a.mod"));
    }

    [Fact]
    public void EachModuleHasAFolderOfItsOwn()
    {
        var a = ModuleConverter.FolderOf(@"C:\mods\song.xm", root);
        Assert.Equal(Path.Combine(root, "cache"), Path.GetDirectoryName(a));
        Assert.StartsWith("song.xm-", Path.GetFileName(a));
        Assert.Equal(a, ModuleConverter.FolderOf(@"C:\MODS\SONG.xm", root), ignoreCase: true);   // the same file, written otherwise
        Assert.NotEqual(a, ModuleConverter.FolderOf(@"C:\other\song.xm", root));
        Assert.Equal(Path.Combine(a, "song.mid"), ModuleConverter.MidiOf(@"C:\mods\song.xm", root));
        // Characters outside ASCII: replaced in the name of the conversion (mod2midi may not read them).
        Assert.Equal("_t_.mid", Path.GetFileName(ModuleConverter.MidiOf(@"C:\mods\été.xm", root)));
    }

    [Fact]
    public void AConversionIsUsedUntilTheModuleChanges()
    {
        var module = Path.Combine(root, "song.xm");
        File.WriteAllText(module, "module");
        Assert.Null(ModuleConverter.Cached(module, root));   // not converted yet
        var midi = ModuleConverter.MidiOf(module, root);
        Directory.CreateDirectory(Path.GetDirectoryName(midi));
        File.WriteAllText(midi, "midi");
        File.SetLastWriteTimeUtc(module, DateTime.UtcNow.AddMinutes(-5));
        Assert.Equal(midi, ModuleConverter.Cached(module, root));
        File.SetLastWriteTimeUtc(module, DateTime.UtcNow.AddMinutes(5));   // the module changed since
        Assert.Null(ModuleConverter.Cached(module, root));
    }

    [Fact]
    public void WithoutMod2midiNothingIsConverted()
    {
        var module = Path.Combine(root, "song.xm");
        File.WriteAllText(module, "module");
        Assert.False(ModuleConverter.IsAvailable(root));
        var error = Assert.Throws<FileNotFoundException>(() => ModuleConverter.Convert(module, root));
        Assert.Contains("mod2midi.exe", error.Message);
        Assert.False(Directory.Exists(Path.Combine(root, "cache")));
    }

    [Fact]
    public void ClosingDeletesTheConversionsOnly()
    {
        var conversion = ModuleConverter.FolderOf(Path.Combine(root, "song.xm"), root);
        Directory.CreateDirectory(conversion);
        File.WriteAllText(Path.Combine(conversion, "song.mid"), "midi");
        File.WriteAllText(Path.Combine(conversion, "song.sf2"), "sf2");
        var other = Path.Combine(root, "cache", "mine");   // not made by the converter: left
        Directory.CreateDirectory(other);
        ModuleConverter.ClearCache(root);
        Assert.False(Directory.Exists(conversion));
        Assert.True(Directory.Exists(other));
        Directory.Delete(other);
        Directory.CreateDirectory(conversion);
        ModuleConverter.ClearCache(root);
        Assert.False(Directory.Exists(Path.Combine(root, "cache")));   // empty: removed too
    }
}
