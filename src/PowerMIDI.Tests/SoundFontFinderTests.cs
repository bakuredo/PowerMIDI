using Melanchall.DryWetMidi.Core;
using PowerMIDI.Core;

namespace PowerMIDI.Tests;

// SoundFont of a MIDI file in SF2 mode (SoundFontFinder): SF_BANK tag, same name, the folder's, then the SoundFonts
// tab's; in a temporary folder.
public sealed class SoundFontFinderTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), $"powermidi-sf2-{Guid.NewGuid():N}");
    readonly string soundFonts;
    const string Default = @"C:\default.sf2";

    public SoundFontFinderTests()
    {
        soundFonts = Path.Combine(root, "soundfonts");
        Directory.CreateDirectory(soundFonts);
    }

    public void Dispose() => Directory.Delete(root, true);

    string File(string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        System.IO.File.WriteAllBytes(path, Array.Empty<byte>());
        return path;
    }

    static MidiFile Tagged(string text) => new(new TrackChunk(new TextEvent(text), new NoteOnEvent()));

    SoundFontFinder.Result Find(string midi, MidiFile file = null) => SoundFontFinder.Find(Path.Combine(root, midi), file, soundFonts, Default);

    [Fact]
    public void Tag_next_to_file_then_in_soundfonts_folder()
    {
        var inFolder = File(@"Album\Bank.sf2");
        var inSoundFonts = File(@"soundfonts\Other.sf2");
        File(@"Album\song.sf2");   // same name: the tag comes first
        var found = Find(@"Album\song.mid", Tagged("SF_BANK=Bank.sf2"));
        Assert.Equal((inFolder, SoundFontFinder.Source.Tag), (found.Path, found.From));
        Assert.Equal(inSoundFonts, Find(@"Album\song.mid", Tagged("sf_bank: Other.sf2")).Path);
        Assert.Equal("Other.sf2", SoundFontFinder.TagValue(Tagged("SF_BANK = \"Other.sf2\"")));
        Assert.Null(SoundFontFinder.TagValue(Tagged("Bank of the song")));
    }

    [Fact]
    public void Tag_written_with_name_found_by_search()
    {
        // The name alone next to the saved file, or in the soundfonts folder; otherwise (or when another file of that name
        // is next to it) the full path.
        var album = File(@"Album\Bank.sf2");
        var shared = File(@"soundfonts\Shared.sf2");
        var elsewhere = File(@"Elsewhere\Far.sf2");
        File(@"Album\Shared.sf2");
        string Tag(string soundFont, string midi) => SoundFontFinder.TagFor(soundFont, Path.Combine(root, midi), soundFonts);
        Assert.Equal("Bank.sf2", Tag(album, @"Album\saved.mid"));
        Assert.Equal("Shared.sf2", Tag(shared, @"Other\saved.mid"));
        Assert.Equal(shared, Tag(shared, @"Album\saved.mid"));   // Album\Shared.sf2 would be found first
        Assert.Equal(elsewhere, Tag(elsewhere, @"Album\saved.mid"));

        // Written at the start of the first track, the times kept; the tag of the file replaced; the same: no change.
        var midi = new MidiFile(new TrackChunk(new NoteOnEvent { DeltaTime = 96 }), new TrackChunk(new NoteOnEvent()));
        Assert.True(SoundFontFinder.WriteTag(midi, "Bank.sf2"));
        var first = midi.GetTrackChunks().First().Events;
        Assert.Equal(("SF_BANK=Bank.sf2", 0L, 96L), (((TextEvent)first[0]).Text, first[0].DeltaTime, first[1].DeltaTime));
        Assert.False(SoundFontFinder.WriteTag(midi, "Bank.sf2"));
        var tagged = Tagged("SF_BANK = \"Old.sf2\"");
        Assert.True(SoundFontFinder.WriteTag(tagged, "New.sf2"));
        Assert.Equal(new[] { "SF_BANK=New.sf2" }, tagged.GetTrackChunks().SelectMany(c => c.Events).OfType<TextEvent>().Select(e => e.Text));
    }

    [Fact]
    public void Missing_tag_file_goes_on_and_is_said()
    {
        var same = File(@"Album\song.sf2");
        var found = Find(@"Album\song.mid", Tagged("SF_BANK=Gone.sf2"));
        Assert.Equal((same, SoundFontFinder.Source.SameName, "Gone.sf2"), (found.Path, found.From, found.Missing));
    }

    // A tag naming a network share or a device: not opened (a file could otherwise make PowerMIDI connect to a computer
    // it names); its file name alone looked for, next to the MIDI file and in the soundfonts folder.
    [Fact]
    public void Network_path_of_tag_not_opened()
    {
        var local = File(@"Album\Bank.sf2");
        var found = Find(@"Album\song.mid", Tagged(@"SF_BANK=\\example.invalid\share\Bank.sf2"));
        Assert.Equal((local, SoundFontFinder.Source.Tag), (found.Path, found.From));
        var device = Find(@"Album\song.mid", Tagged(@"SF_BANK=//?/UNC/example.invalid/share/Bank.sf2"));
        Assert.Equal(local, device.Path);

        var gone = Find(@"Other\song.mid", Tagged(@"SF_BANK=\\example.invalid\share\Gone.sf2"));
        Assert.Equal((Default, SoundFontFinder.Source.Default, @"\\example.invalid\share\Gone.sf2"), (gone.Path, gone.From, gone.Missing));
        Assert.Null(SoundFontFinder.TagPath(Path.Combine(root, @"Other\song.mid"), Tagged(@"SF_BANK=\\example.invalid\share\"), soundFonts, out var missing));
        Assert.Equal(@"\\example.invalid\share\", missing);
    }

    [Fact]
    public void Only_soundfont_of_folder_or_the_one_named_after_it()
    {
        var only = File(@"Solo\bank.sf2");
        Assert.Equal((only, SoundFontFinder.Source.Folder), (Find(@"Solo\a.mid").Path, Find(@"Solo\a.mid").From));

        var named = File(@"Game\Game.sf2");
        File(@"Game\extra.sf2");
        Assert.Equal(named, Find(@"Game\x.mid").Path);

        File(@"Mixed\one.sf2");
        File(@"Mixed\two.sf2");
        var none = Find(@"Mixed\x.mid");
        Assert.Equal((Default, SoundFontFinder.Source.Default), (none.Path, none.From));
    }

    // The Folder setting of PowerMIDI.ini: none, the soundfonts folder next to the program; a full path as it is; a
    // relative one from the program's folder; environment variables replaced; quotes taken off.
    [Fact]
    public void Folder_of_setting()
    {
        const string program = @"C:\Apps\PowerMIDI";
        Assert.Equal(@"C:\Apps\PowerMIDI\soundfonts", SoundFontFinder.FolderOf("", program));
        Assert.Equal(@"C:\Apps\PowerMIDI\soundfonts", SoundFontFinder.FolderOf(null, program));
        Assert.Equal(@"D:\Music\SF2", SoundFontFinder.FolderOf(@"D:\Music\SF2", program));
        Assert.Equal(@"C:\Apps\SoundFonts", SoundFontFinder.FolderOf(@"..\SoundFonts", program));
        Assert.Equal(@"D:\Music\SF2", SoundFontFinder.FolderOf("  \"D:\\Music\\SF2\"  ", program));
        var profile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.Equal(Path.Combine(profile, "SoundFonts"), SoundFontFinder.FolderOf(@"%USERPROFILE%\SoundFonts", program));
    }
}
