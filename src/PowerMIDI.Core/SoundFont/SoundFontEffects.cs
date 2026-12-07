using System.Globalization;

namespace PowerMIDI.Core;

// Reverb and chorus of the SoundFont engine (FluidSynth), set in the Effects tab in SF2 mode. They are settings of the
// engine, not of a track: kept from one track to the next, remembered in PowerMIDI.ini ([SoundFont]). A value is the
// position of its slider (a whole number); FluidSynth's value is position × Scale.
// Defaults: the reverb recommended for FluidSynth by the author of GeneralUser GS (its README, section 3.0.2: the reverb
// of FluidSynth 2.4, room size 0.5, damping 0.3, width 0.8, level 0.7); the chorus chosen by ear by the user (2026-12-02),
// lighter than both FluidSynth's and GeneralUser's: 3 voices, level 0.17, speed 0.37 Hz, depth 2.0 ms, sine.
// Global page of the Effects tab: a filter of every note (FluidSynth's custom filter: off, low pass or high pass, its
// cutoff and resonance; see SoundFontOutput.SetGlobalFilter); the attack and release of every note (SetGlobalEnvelope)
// and the dynamics (velocity curve, SetDynamics); the global sends (%): a send to the reverb / chorus added to every note
// of all the channels, whatever their CC91 / CC93 (a file that leaves them at 0 gets some), or taken from it (below 0: a
// SoundFont with too much reverb or chorus); 5 % of reverb and no chorus by default (see SoundFontOutput.SetGlobalSends);
// the gain and the limiter of the output (0.5, off by default).
public static class SoundFontEffects
{
    // Block (Reverb / Chorus / Global: the page of the Effects tab), label, INI key, slider range and default (positions),
    // scale, decimals and unit of the text; Choices: a list instead of a slider (its texts, by value). Zero: the position
    // of FluidSynth's 0 (FluidSynth's value is (position - Zero) × Scale), for the values that go below 0: the positions of
    // the page stay at 0 or more (a negative one is shown as "auto").
    public sealed record Param(string Block, string Label, string Key, int Min, int Max, int Default, double Scale,
                               int Decimals = 0, string Unit = "", string[] Choices = null, int Zero = 0);

    public const int ReverbOn = 0, RoomSize = 1, Damping = 2, Width = 3, ReverbLevel = 4,
                     ChorusOn = 5, Voices = 6, ChorusLevel = 7, Speed = 8, Depth = 9, Wave = 10,
                     ReverbSend = 11, ChorusSend = 12, FilterType = 13, FilterCutoff = 14, FilterResonance = 15,
                     Attack = 16, Release = 17, Dynamics = 18, Limiter = 19, Gain = 20;
    // The effect itself (and its presets): reverb ReverbOn .. ChorusFirst - 1, chorus ChorusFirst .. ChorusEnd - 1. Then
    // the global sends and the filter (Global page).
    public const int ChorusFirst = ChorusOn, ChorusEnd = Wave + 1;
    public const int FilterOff = 0, LowPass = 1, HighPass = 2;   // FilterType (fluid_iir_filter_type)

    static readonly string[] OffOn = { "Off", "On" };

    public static readonly Param[] Params =
    {
        new("Reverb", "Reverb", "ReverbOn", 0, 1, 1, 1, Choices: OffOn),
        new("Reverb", "Room size", "ReverbRoomSize", 0, 100, 50, 0.01, 2),
        new("Reverb", "Damping", "ReverbDamping", 0, 100, 30, 0.01, 2),
        new("Reverb", "Width", "ReverbWidth", 0, 100, 8, 0.1, 1),
        new("Reverb", "Level", "ReverbLevel", 0, 100, 70, 0.01, 2),
        new("Chorus", "Chorus", "ChorusOn", 0, 1, 1, 1, Choices: OffOn),
        new("Chorus", "Voices", "ChorusVoices", 0, 99, 3, 1),
        new("Chorus", "Level", "ChorusLevel", 0, 200, 17, 0.01, 2),
        new("Chorus", "Speed", "ChorusSpeed", 10, 500, 37, 0.01, 2, " Hz"),
        new("Chorus", "Depth", "ChorusDepth", 0, 210, 20, 0.1, 1, " ms"),
        new("Chorus", "Wave", "ChorusWave", 0, 1, 0, 1, Choices: new[] { "Sine", "Triangle" }),
        // Global sends: -100..+100 % (positions 0..200, 0 % at 100): added to the send of every note, or taken from it
        // (a SoundFont with too much of an effect); 5 % of reverb by default.
        new("Global", "Reverb send", "ReverbGlobalSend", 0, 200, 105, 1, 0, " %", Zero: 100),
        new("Global", "Chorus send", "ChorusGlobalSend", 0, 200, 100, 1, 0, " %", Zero: 100),
        new("Global", "Type", "FilterType", 0, 2, FilterOff, 1, Choices: new[] { "Off", "Low pass", "High pass" }),   // under heading Filter
        // Cutoff: tens of cents above 8.18 Hz (MIDI note 0), 150..1350 = 19 Hz..19.9 kHz (shown in Hz, see Format): a
        // slider even in pitch. Resonance: tenths of dB (FluidSynth's centibels), 0..24 dB.
        new("Global", "Cutoff", "FilterCutoff", 150, 1350, 1350, 10),
        new("Global", "Resonance", "FilterResonance", 0, 240, 0, 0.1, 1, " dB"),
        // Attack and release of every note: hundreds of timecents (1200 = twice as long), -4800..4800 = ÷16..×16 (positions
        // 0..96, ×1 at 48), shown as a factor (see Format). Dynamics: velocity curve in %, 100 = as played (see
        // SoundFontOutput.SetDynamics). Limiter: FluidSynth's, set when the engine is created (SoundFontOutput: its change
        // restarts it).
        new("Global", "Attack", "GlobalAttack", 0, 96, 48, 100, Zero: 48),
        new("Global", "Release", "GlobalRelease", 0, 96, 48, 100, Zero: 48),
        new("Global", "Dynamics", "Dynamics", 0, 200, 100, 1, 0, " %"),
        new("Global", "Limiter", "Limiter", 0, 1, 0, 1, Choices: OffOn),
        // Gain: volume of the engine at full master volume, 0..2 in steps of 0.05 (positions 0..40); PowerMIDI's default
        // 0.5 (FluidSynth's 0.2 is quiet next to a module). In the SoundFonts tab before 2026-12-07 (same INI key).
        new("Global", "Gain", "Gain", 0, 40, 10, 0.05, 2),
    };
    public static int Count => Params.Length;

    // ---------- Presets ----------
    // A preset of a page (Reverb: the parameters 0 .. ChorusFirst - 1; Chorus: ChorusFirst .. ChorusEnd - 1; not the
    // global sends, which are not the character of the effect): its name and the positions of those parameters, in
    // order. The first one: the defaults; the others: the GS macros of
    // the SC-88 / SC-8850, as FluidSynth can approach them (its reverb is of the Freeverb kind, its chorus a plain one),
    // set by ear as starting points. Not offered: the GS Delay and Panning Delay (FluidSynth's reverb has no echo),
    // Flanger and Short Delay (its chorus has no feedback).
    public sealed record Preset(string Name, int[] Values);

    static int[] Defaults(int first, int last) => Params[first..last].Select(p => p.Default).ToArray();

    // On, room size, damping, width, level.
    public static readonly Preset[] ReverbPresets =
    {
        new("Default", Defaults(0, ChorusFirst)),
        new("Room 1", new[] { 1, 30, 50, 6, 60 }),
        new("Room 2", new[] { 1, 40, 45, 7, 65 }),
        new("Room 3", new[] { 1, 55, 60, 8, 65 }),
        new("Hall 1", new[] { 1, 70, 35, 10, 70 }),
        new("Hall 2", new[] { 1, 85, 25, 10, 75 }),
        new("Plate", new[] { 1, 60, 10, 10, 65 }),
    };

    // On, voices, level, speed, depth, wave.
    public static readonly Preset[] ChorusPresets =
    {
        new("Default", Defaults(ChorusFirst, ChorusEnd)),
        new("Chorus 1", new[] { 1, 3, 50, 37, 20, 0 }),
        new("Chorus 2", new[] { 1, 3, 60, 110, 50, 0 }),
        new("Chorus 3", new[] { 1, 4, 70, 37, 60, 0 }),
        new("Chorus 4", new[] { 1, 5, 75, 110, 45, 0 }),
        new("Feedback Chorus", new[] { 1, 6, 90, 24, 80, 0 }),
    };

    // The presets of the page starting at parameter first (0 or ChorusFirst).
    public static Preset[] PresetsOf(int first) => first == ChorusFirst ? ChorusPresets : ReverbPresets;

    // The preset the values of a page are (its place in the list), or -1: values set by hand.
    public static int PresetIndex(int first) =>
        Array.FindIndex(PresetsOf(first), preset => preset.Values.Select((v, i) => values[first + i] == v).All(same => same));

    // Sets the values of a page to those of a preset (not given to the engine: see Apply).
    public static void SetPreset(int first, int index)
    {
        var preset = PresetsOf(first)[index];
        for (int i = 0; i < preset.Values.Length; i++) Set(first + i, preset.Values[i]);
    }

    static readonly int[] values = Params.Select(p => p.Default).ToArray();

    public static int Value(int p) => values[p];
    public static double Real(int p) => RealOf(p, values[p]);
    static double RealOf(int p, int value) => (value - Params[p].Zero) * Params[p].Scale;
    public static bool IsChanged(int p) => values[p] != DefaultOf(p);

    // Default of a parameter (right click, not in PowerMIDI.ini): the cutoff where the filter type leaves the sound as it
    // is (high pass: the lowest; otherwise the highest), so the cutoff of a high pass goes back to 19 Hz, not 19.9 kHz.
    public static int DefaultOf(int p) =>
        p == FilterCutoff && values[FilterType] == HighPass ? Params[p].Min : Params[p].Default;

    // Another filter type: its cutoff where it leaves the sound as it is (low pass: the highest; high pass: the lowest), to
    // move from there; a high pass at the cutoff of a low pass would leave almost nothing.
    public static void Set(int p, int value)
    {
        int old = values[p];
        values[p] = Math.Clamp(value, Params[p].Min, Params[p].Max);
        if (p == FilterType && values[p] != old && values[p] != FilterOff)
            values[FilterCutoff] = values[p] == LowPass ? Params[FilterCutoff].Max : Params[FilterCutoff].Min;
    }
    // (The filter type before the cutoff: Reset and Read go in the order of the parameters.)
    public static void Clear(int p) => values[p] = DefaultOf(p);
    public static void Reset() { for (int p = 0; p < Count; p++) Clear(p); }

    // Text of a value: its choice, or FluidSynth's value with its unit (e.g. "0.36 Hz"); the cutoff in Hz ("440 Hz",
    // "2.5 kHz"); a value that goes below 0 with its sign ("+5 %", "-30 %").
    public static string Format(int p, int value)
    {
        var param = Params[p];
        if (param.Choices != null) return value >= 0 && value < param.Choices.Length ? param.Choices[value] : value.ToString();
        double real = RealOf(p, value);
        if (p == FilterCutoff)
        {
            double hz = 8.1758 * Math.Pow(2, real / 1200);
            return hz < 1000 ? hz.ToString("0", CultureInfo.InvariantCulture) + " Hz" : (hz / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " kHz";
        }
        if (p is Attack or Release)   // the time of each note multiplied by
        {
            double factor = Math.Pow(2, real / 1200);
            return "×" + factor.ToString(factor < 10 ? "0.00" : "0.0", CultureInfo.InvariantCulture);
        }
        var text = real.ToString("F" + param.Decimals, CultureInfo.InvariantCulture) + param.Unit;
        return param.Zero != 0 && real > 0 ? "+" + text : text;
    }

    // Given to the engine (null: none). Called after each change: a few calls, the engine applies them at once (the
    // global sends: to the notes played from then on).
    public static void Apply(SoundFontOutput engine)
    {
        engine?.SetReverb(values[ReverbOn] == 1, Real(RoomSize), Real(Damping), Real(Width), Real(ReverbLevel));
        engine?.SetChorus(values[ChorusOn] == 1, values[Voices], Real(ChorusLevel), Real(Speed), Real(Depth), values[Wave]);
        engine?.SetGlobalSends(Real(ReverbSend), Real(ChorusSend));   // % (negative: taken from the sends)
        engine?.SetGlobalFilter(values[FilterType], Real(FilterCutoff), values[FilterResonance]);   // cents, centibels
        engine?.SetGlobalEnvelope(Real(Attack), Real(Release));   // timecents
        engine?.SetDynamics(values[Dynamics]);
        engine?.SetGain(Real(Gain));
        // (the limiter: read when the engine is created)
    }

    // ---------- PowerMIDI.ini: FluidSynth's values (e.g. ChorusSpeed=0.36), only those changed ----------
    public static void Read(IniFile ini)
    {
        for (int p = 0; p < Count; p++)
        {
            var text = ini.Get("SoundFont", Params[p].Key);
            values[p] = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)
                ? Math.Clamp((int)Math.Round(real / Params[p].Scale) + Params[p].Zero, Params[p].Min, Params[p].Max)
                : DefaultOf(p);
        }
    }

    public static void Write(IniFile ini)
    {
        for (int p = 0; p < Count; p++)
            if (IsChanged(p)) ini.Set("SoundFont", Params[p].Key, Real(p).ToString("0.###", CultureInfo.InvariantCulture));
    }
}
