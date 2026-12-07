using PowerMIDI.Core;

namespace PowerMIDI.Tests;

// Reverb and chorus of the SoundFont engine (SoundFontEffects): the defaults (reverb recommended by the author of
// GeneralUser GS, chorus chosen by the user, 5 % of global reverb send), their texts, and PowerMIDI.ini (only the values
// changed, in FluidSynth's units).
[Collection("ChannelMixer")]   // static values, as the other settings modules
public class SoundFontEffectsTests
{
    [Fact]
    public void Defaults_are_the_recommended_ones()
    {
        SoundFontEffects.Reset();
        Assert.Equal(1, SoundFontEffects.Value(SoundFontEffects.ReverbOn));
        Assert.Equal(0.5, SoundFontEffects.Real(SoundFontEffects.RoomSize), 6);
        Assert.Equal(0.3, SoundFontEffects.Real(SoundFontEffects.Damping), 6);
        Assert.Equal(0.8, SoundFontEffects.Real(SoundFontEffects.Width), 6);
        Assert.Equal(0.7, SoundFontEffects.Real(SoundFontEffects.ReverbLevel), 6);
        Assert.Equal(3, SoundFontEffects.Value(SoundFontEffects.Voices));
        Assert.Equal(0.17, SoundFontEffects.Real(SoundFontEffects.ChorusLevel), 6);
        Assert.Equal(0.37, SoundFontEffects.Real(SoundFontEffects.Speed), 6);
        Assert.Equal(2.0, SoundFontEffects.Real(SoundFontEffects.Depth), 6);
        Assert.Equal(0, SoundFontEffects.Value(SoundFontEffects.Wave));
        Assert.Equal(5, SoundFontEffects.Real(SoundFontEffects.ReverbSend));     // %
        Assert.Equal(0, SoundFontEffects.Real(SoundFontEffects.ChorusSend));
        Assert.Equal(0, SoundFontEffects.Real(SoundFontEffects.Attack));         // timecents: as each note's own
        Assert.Equal(0, SoundFontEffects.Real(SoundFontEffects.Release));
        Assert.Equal(0.5, SoundFontEffects.Real(SoundFontEffects.Gain), 6);   // PowerMIDI's (FluidSynth's: 0.2)
        Assert.Equal(SoundFontEffects.FilterOff, SoundFontEffects.Value(SoundFontEffects.FilterType));
        // Every position of the page 0 or more (a negative one would be shown as "auto").
        Assert.All(SoundFontEffects.Params, p => Assert.True(p.Min >= 0, p.Key));
        Assert.All(Enumerable.Range(0, SoundFontEffects.Count), p => Assert.False(SoundFontEffects.IsChanged(p)));
    }

    [Fact]
    public void Texts_with_units()
    {
        Assert.Equal("0.36 Hz", SoundFontEffects.Format(SoundFontEffects.Speed, 36));
        Assert.Equal("3.6 ms", SoundFontEffects.Format(SoundFontEffects.Depth, 36));
        Assert.Equal("0.50", SoundFontEffects.Format(SoundFontEffects.RoomSize, 50));
        Assert.Equal("Off", SoundFontEffects.Format(SoundFontEffects.ReverbOn, 0));
        Assert.Equal("Triangle", SoundFontEffects.Format(SoundFontEffects.Wave, 1));
        // Filter cutoff (tens of cents above 8.18 Hz) in Hz; resonance in dB.
        Assert.Equal("440 Hz", SoundFontEffects.Format(SoundFontEffects.FilterCutoff, 690));
        Assert.Equal("19.9 kHz", SoundFontEffects.Format(SoundFontEffects.FilterCutoff, 1350));
        Assert.Equal("19 Hz", SoundFontEffects.Format(SoundFontEffects.FilterCutoff, 150));
        Assert.Equal("12.0 dB", SoundFontEffects.Format(SoundFontEffects.FilterResonance, 120));
        Assert.Equal("High pass", SoundFontEffects.Format(SoundFontEffects.FilterType, SoundFontEffects.HighPass));
        // Attack / release: a factor of each note's own time (hundreds of timecents, ×1 at 48).
        Assert.Equal("×1.00", SoundFontEffects.Format(SoundFontEffects.Release, 48));
        Assert.Equal("×2.00", SoundFontEffects.Format(SoundFontEffects.Release, 60));
        Assert.Equal("×0.50", SoundFontEffects.Format(SoundFontEffects.Attack, 36));
        Assert.Equal("×0.06", SoundFontEffects.Format(SoundFontEffects.Attack, 0));
        Assert.Equal("×16.0", SoundFontEffects.Format(SoundFontEffects.Attack, 96));
        // Global sends: added or taken (0 % at 100).
        Assert.Equal("+5 %", SoundFontEffects.Format(SoundFontEffects.ReverbSend, 105));
        Assert.Equal("0 %", SoundFontEffects.Format(SoundFontEffects.ChorusSend, 100));
        Assert.Equal("-30 %", SoundFontEffects.Format(SoundFontEffects.ChorusSend, 70));
        Assert.Equal("-100 %", SoundFontEffects.Format(SoundFontEffects.ReverbSend, 0));
        Assert.Equal("100 %", SoundFontEffects.Format(SoundFontEffects.Dynamics, 100));
        Assert.Equal("Off", SoundFontEffects.Format(SoundFontEffects.Limiter, 0));
        Assert.Equal("0.50", SoundFontEffects.Format(SoundFontEffects.Gain, 10));
        Assert.Equal("2.00", SoundFontEffects.Format(SoundFontEffects.Gain, 40));
    }

    [Fact]
    public void Gain_read_from_the_key_of_the_SoundFonts_tab()
    {
        try
        {
            // The key Gain written by the SoundFonts tab before (0..2): the same value; out of range kept within it.
            var ini = new IniFile();
            ini.Set("SoundFont", "Gain", "0.75");
            SoundFontEffects.Read(ini);
            Assert.Equal(15, SoundFontEffects.Value(SoundFontEffects.Gain));
            ini.Set("SoundFont", "Gain", "0.35");
            SoundFontEffects.Read(ini);
            Assert.Equal(7, SoundFontEffects.Value(SoundFontEffects.Gain));
            ini.Set("SoundFont", "Gain", "9");
            SoundFontEffects.Read(ini);
            Assert.Equal(2, SoundFontEffects.Real(SoundFontEffects.Gain), 6);

            SoundFontEffects.Set(SoundFontEffects.Gain, 15);
            var written = new IniFile();
            SoundFontEffects.Write(written);
            Assert.Equal("0.75", written.Get("SoundFont", "Gain"));
            SoundFontEffects.Reset();
            written = new IniFile();
            SoundFontEffects.Write(written);
            Assert.Null(written.Get("SoundFont", "Gain"));   // default: not written
        }
        finally { SoundFontEffects.Reset(); }
    }

    [Fact]
    public void Dynamics_curve_of_the_velocities()
    {
        Assert.Equal(30, SoundFontOutput.VelocityCurve(30, 1));      // 100 %: as played
        Assert.Equal(127, SoundFontOutput.VelocityCurve(30, 0));     // 0 %: all at full
        Assert.Equal(62, SoundFontOutput.VelocityCurve(30, 0.5));    // 50 %: soft notes louder
        Assert.Equal(7, SoundFontOutput.VelocityCurve(30, 2));       // 200 %: softer
        Assert.Equal(127, SoundFontOutput.VelocityCurve(127, 2));    // full stays full
        Assert.Equal(1, SoundFontOutput.VelocityCurve(1, 3));        // never 0 (a Note Off)
    }

    [Fact]
    public void Another_filter_type_starts_where_the_sound_is_unchanged()
    {
        try
        {
            SoundFontEffects.Reset();
            SoundFontEffects.Set(SoundFontEffects.FilterType, SoundFontEffects.HighPass);
            Assert.Equal(150, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));     // lowest: nothing cut
            SoundFontEffects.Set(SoundFontEffects.FilterCutoff, 900);
            SoundFontEffects.Set(SoundFontEffects.FilterType, SoundFontEffects.HighPass);  // the same: cutoff kept
            Assert.Equal(900, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));
            SoundFontEffects.Set(SoundFontEffects.FilterType, SoundFontEffects.LowPass);
            Assert.Equal(1350, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));    // highest
            SoundFontEffects.Set(SoundFontEffects.FilterCutoff, 800);
            SoundFontEffects.Set(SoundFontEffects.FilterType, SoundFontEffects.FilterOff);
            Assert.Equal(800, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));     // off: kept
            var ini = new IniFile();
            SoundFontEffects.Set(SoundFontEffects.FilterType, SoundFontEffects.LowPass);
            SoundFontEffects.Set(SoundFontEffects.FilterCutoff, 800);
            SoundFontEffects.Write(ini);
            Assert.Equal("8000", ini.Get("SoundFont", "FilterCutoff"));   // cents
            Assert.Equal("1", ini.Get("SoundFont", "FilterType"));
        }
        finally { SoundFontEffects.Reset(); }
    }

    [Fact]
    public void Cutoff_back_to_where_the_filter_type_leaves_the_sound()
    {
        try
        {
            // High pass: right click on the cutoff back to the lowest (19 Hz), not the highest of a low pass.
            SoundFontEffects.Reset();
            SoundFontEffects.Set(SoundFontEffects.FilterType, SoundFontEffects.HighPass);
            Assert.False(SoundFontEffects.IsChanged(SoundFontEffects.FilterCutoff));
            SoundFontEffects.Set(SoundFontEffects.FilterCutoff, 900);
            Assert.True(SoundFontEffects.IsChanged(SoundFontEffects.FilterCutoff));
            SoundFontEffects.Clear(SoundFontEffects.FilterCutoff);
            Assert.Equal(150, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));
            Assert.Equal(150, SoundFontEffects.DefaultOf(SoundFontEffects.FilterCutoff));

            // In PowerMIDI.ini: the type only (its cutoff unchanged), read back at the lowest.
            var ini = new IniFile();
            SoundFontEffects.Write(ini);
            Assert.Equal("2", ini.Get("SoundFont", "FilterType"));
            Assert.Null(ini.Get("SoundFont", "FilterCutoff"));
            SoundFontEffects.Reset();
            Assert.Equal(1350, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));
            SoundFontEffects.Read(ini);
            Assert.Equal(SoundFontEffects.HighPass, SoundFontEffects.Value(SoundFontEffects.FilterType));
            Assert.Equal(150, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));

            // Low pass: back to the highest.
            SoundFontEffects.Set(SoundFontEffects.FilterType, SoundFontEffects.LowPass);
            SoundFontEffects.Set(SoundFontEffects.FilterCutoff, 700);
            SoundFontEffects.Clear(SoundFontEffects.FilterCutoff);
            Assert.Equal(1350, SoundFontEffects.Value(SoundFontEffects.FilterCutoff));
        }
        finally { SoundFontEffects.Reset(); }
    }

    [Fact]
    public void Ini_keeps_the_changed_values()
    {
        try
        {
            SoundFontEffects.Reset();
            SoundFontEffects.Set(SoundFontEffects.Speed, 120);
            SoundFontEffects.Set(SoundFontEffects.ReverbOn, 0);
            SoundFontEffects.Set(SoundFontEffects.Voices, 500);   // out of range: kept within it
            SoundFontEffects.Set(SoundFontEffects.ChorusSend, 125);   // +25 %
            SoundFontEffects.Set(SoundFontEffects.ReverbSend, 70);    // -30 %
            SoundFontEffects.Set(SoundFontEffects.Attack, 36);        // ×0.50
            var ini = new IniFile();
            SoundFontEffects.Write(ini);
            Assert.Equal("1.2", ini.Get("SoundFont", "ChorusSpeed"));
            Assert.Equal("25", ini.Get("SoundFont", "ChorusGlobalSend"));
            Assert.Equal("-30", ini.Get("SoundFont", "ReverbGlobalSend"));
            Assert.Equal("-1200", ini.Get("SoundFont", "GlobalAttack"));   // timecents
            Assert.Equal("0", ini.Get("SoundFont", "ReverbOn"));
            Assert.Null(ini.Get("SoundFont", "ReverbLevel"));      // default: not written
            Assert.Null(ini.Get("SoundFont", "GlobalRelease"));

            SoundFontEffects.Reset();
            SoundFontEffects.Read(ini);
            Assert.Equal(120, SoundFontEffects.Value(SoundFontEffects.Speed));
            Assert.Equal(0, SoundFontEffects.Value(SoundFontEffects.ReverbOn));
            Assert.Equal(99, SoundFontEffects.Value(SoundFontEffects.Voices));
            Assert.Equal(125, SoundFontEffects.Value(SoundFontEffects.ChorusSend));
            Assert.Equal(70, SoundFontEffects.Value(SoundFontEffects.ReverbSend));
            Assert.Equal(-30, SoundFontEffects.Real(SoundFontEffects.ReverbSend));
            Assert.Equal(36, SoundFontEffects.Value(SoundFontEffects.Attack));
            Assert.Equal(48, SoundFontEffects.Value(SoundFontEffects.Release));
            Assert.False(SoundFontEffects.IsChanged(SoundFontEffects.ReverbLevel));
        }
        finally { SoundFontEffects.Reset(); }
    }

    [Fact]
    public void Presets_set_values_of_their_page()
    {
        try
        {
            // Each preset: one value per parameter of its page, within its range; the first one: the defaults.
            foreach (var (first, last) in new[] { (0, SoundFontEffects.ChorusFirst), (SoundFontEffects.ChorusFirst, SoundFontEffects.ChorusEnd) })
            {
                var presets = SoundFontEffects.PresetsOf(first);
                Assert.Equal("Default", presets[0].Name);
                Assert.Equal(presets.Length, presets.Select(x => x.Name).Distinct().Count());
                foreach (var preset in presets)
                {
                    Assert.Equal(last - first, preset.Values.Length);
                    for (int i = 0; i < preset.Values.Length; i++)
                        Assert.InRange(preset.Values[i], SoundFontEffects.Params[first + i].Min, SoundFontEffects.Params[first + i].Max);
                }
            }
            SoundFontEffects.Reset();
            Assert.Equal(0, SoundFontEffects.PresetIndex(0));
            Assert.Equal(0, SoundFontEffects.PresetIndex(SoundFontEffects.ChorusFirst));

            // Hall 2: the values of the reverb page only (its global send kept, and not part of the preset); one of them
            // moved: no preset (values set by hand).
            int hall2 = Array.FindIndex(SoundFontEffects.ReverbPresets, x => x.Name == "Hall 2");
            SoundFontEffects.Set(SoundFontEffects.ReverbSend, 130);
            SoundFontEffects.SetPreset(0, hall2);
            Assert.Equal(hall2, SoundFontEffects.PresetIndex(0));
            Assert.Equal(130, SoundFontEffects.Value(SoundFontEffects.ReverbSend));
            Assert.Equal("+30 %", SoundFontEffects.Format(SoundFontEffects.ReverbSend, 130));
            Assert.Equal(0.85, SoundFontEffects.Real(SoundFontEffects.RoomSize), 6);
            Assert.Equal(0, SoundFontEffects.PresetIndex(SoundFontEffects.ChorusFirst));
            SoundFontEffects.Set(SoundFontEffects.Damping, 90);
            Assert.Equal(-1, SoundFontEffects.PresetIndex(0));

            // Chorus 3 after the chorus switched off: the preset switches it on again.
            int chorus3 = Array.FindIndex(SoundFontEffects.ChorusPresets, x => x.Name == "Chorus 3");
            SoundFontEffects.Set(SoundFontEffects.ChorusOn, 0);
            SoundFontEffects.SetPreset(SoundFontEffects.ChorusFirst, chorus3);
            Assert.Equal(1, SoundFontEffects.Value(SoundFontEffects.ChorusOn));
            Assert.Equal("6.0 ms", SoundFontEffects.Format(SoundFontEffects.Depth, SoundFontEffects.Value(SoundFontEffects.Depth)));
        }
        finally { SoundFontEffects.Reset(); }
    }
}
