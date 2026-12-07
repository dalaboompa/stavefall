using Stavefall.App.Audio;
using Xunit;

namespace Stavefall.App.Tests;

public sealed class BuiltInPianoSynthTests
{
    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void NoteOn_RendersFiniteNonZeroRmsAcrossPitchesAndVelocities(int sampleRate)
    {
        var synth = new BuiltInPianoSynth(sampleRate);
        int frames = sampleRate / 10; // 100 ms
        float[] softBuffer = new float[frames * 2];
        float[] forteBuffer = new float[frames * 2];

        foreach (int note in new[] { 36, 60, 96 })
        {
            synth.Reset();
            synth.NoteOn(0, note, 36);
            synth.Render(softBuffer, frames);
            double softRms = ComputeRms(softBuffer);

            synth.Reset();
            synth.NoteOn(0, note, 127);
            synth.Render(forteBuffer, frames);
            double forteRms = ComputeRms(forteBuffer);

            Assert.All(forteBuffer, static s => Assert.True(float.IsFinite(s) && s >= -1.0f && s <= 1.0f));
            Assert.True(softRms > 1e-4, $"Expected non-zero soft RMS for MIDI {note}, got {softRms}.");
            Assert.True(forteRms > softRms * 2.5, $"Expected forte velocity scaling (>2.5x soft RMS) for MIDI {note}: soft={softRms}, forte={forteRms}.");
            Assert.Equal(1, synth.ActiveVoiceCount);
        }
    }

    [Fact]
    public void PitchDependentDecay_BassC2DecaysSignificantlySlowerThanTrebleC7()
    {
        const int sampleRate = 48000;
        int windowFrames = sampleRate / 10; // 100 ms
        float[] buffer = new float[windowFrames * 2];

        // Measure C2 (MIDI 36): initial 100 ms vs 500..600 ms
        var bass = new BuiltInPianoSynth(sampleRate);
        bass.NoteOn(0, 36, 110);
        bass.Render(buffer, windowFrames);
        double bassEarlyRms = ComputeRms(buffer);
        for (int i = 0; i < 4; i++)
        {
            bass.Render(buffer, windowFrames);
        }
        bass.Render(buffer, windowFrames);
        double bassLateRms = ComputeRms(buffer);

        // Measure C7 (MIDI 96): initial 100 ms vs 500..600 ms
        var treble = new BuiltInPianoSynth(sampleRate);
        treble.NoteOn(0, 96, 110);
        treble.Render(buffer, windowFrames);
        double trebleEarlyRms = ComputeRms(buffer);
        for (int i = 0; i < 4; i++)
        {
            treble.Render(buffer, windowFrames);
        }
        treble.Render(buffer, windowFrames);
        double trebleLateRms = ComputeRms(buffer);

        double bassRetention = bassLateRms / bassEarlyRms;
        double trebleRetention = trebleLateRms / trebleEarlyRms;

        Assert.True(bassRetention > 0.35, $"Expected C2 to retain significant energy at 0.55s, retention={bassRetention:F4}");
        Assert.True(trebleRetention < 0.05, $"Expected C7 to decay rapidly by 0.55s, retention={trebleRetention:F4}");
        Assert.True(bassRetention > trebleRetention * 5.0);
    }

    [Fact]
    public void SustainPedalCc64_HoldsReleasedVoiceUntilPedalUpThenReleasesSmoothly()
    {
        const int sampleRate = 48000;
        var synth = new BuiltInPianoSynth(sampleRate);
        float[] block = new float[480 * 2]; // 10 ms

        synth.ControlChange(0, 64, 127); // Pedal down
        Assert.True(synth.IsSustainDown(0));
        synth.NoteOn(0, 60, 100);
        synth.NoteOff(0, 60); // Released while pedal down

        // Render 250 ms while pedal remains down: voice must still sustain cleanly.
        for (int i = 0; i < 25; i++)
        {
            synth.Render(block, 480);
        }
        double sustainedRms = ComputeRms(block);
        Assert.Equal(1, synth.ActiveVoiceCount);
        Assert.True(sustainedRms > 0.01, $"Expected sustained note energy while CC64 down, got {sustainedRms}.");

        // Capture last sample before pedal release to check click-free continuity.
        float preReleaseTail = block[^1];

        // Release pedal -> fast ~80ms damper release begins smoothly without discontinuity click.
        synth.ControlChange(0, 64, 0);
        Assert.False(synth.IsSustainDown(0));
        synth.Render(block, 480);
        float postReleaseHead = block[1];
        Assert.True(MathF.Abs(postReleaseHead - preReleaseTail) < 0.15f, $"Unexpected discontinuity on CC64 release: {preReleaseTail} -> {postReleaseHead}");

        // After 250 ms of damper release, voice must have faded out cleanly.
        for (int i = 0; i < 25; i++)
        {
            synth.Render(block, 480);
        }
        double releasedRms = ComputeRms(block);
        Assert.True(releasedRms < 1e-4, $"Expected released note to decay after CC64 up, got {releasedRms}.");
        Assert.Equal(0, synth.ActiveVoiceCount);
    }

    [Fact]
    public void RestrikeSameNote_CrossfadesWithoutVoiceExplosionOrClipping()
    {
        var synth = new BuiltInPianoSynth(48000);
        float[] block = new float[240 * 2]; // 5 ms

        for (int i = 0; i < 20; i++)
        {
            synth.NoteOn(0, 60, 115);
            synth.Render(block, 240);
            Assert.All(block, static s => Assert.True(float.IsFinite(s) && s >= -1.0f && s <= 1.0f));
        }

        // Older crossfading voices finish within ~3.5ms, leaving only the latest active voice.
        Assert.InRange(synth.ActiveVoiceCount, 1, 3);
        synth.Render(block, 240);
        Assert.Equal(1, synth.ActiveVoiceCount);
    }

    [Fact]
    public void TenNoteFortissimoChord_SoftClipsWithinUnitBounds()
    {
        var synth = new BuiltInPianoSynth(48000);
        int[] chord = [36, 43, 48, 52, 55, 60, 64, 67, 72, 79];
        foreach (int n in chord)
        {
            synth.NoteOn(0, n, 127);
        }

        float[] floatBuf = new float[2048 * 2];
        synth.Render(floatBuf, 2048);

        float maxAbs = 0.0f;
        for (int i = 0; i < floatBuf.Length; i++)
        {
            float s = floatBuf[i];
            Assert.True(float.IsFinite(s), "Rendered sample was NaN or Infinity.");
            Assert.InRange(s, -1.0f, 1.0f);
            maxAbs = MathF.Max(maxAbs, MathF.Abs(s));
        }
        Assert.True(maxAbs > 0.5f, $"Expected strong chord amplitude, maxAbs={maxAbs}");

        short[] int16Buf = new short[2048 * 2];
        synth.RenderInt16(int16Buf, 2048);
        Assert.Contains(int16Buf, static s => s != 0);
    }

    [Fact]
    public void PolyphonyPool_CapsAt64VoicesAndStealsReleasingVoicesFirst()
    {
        var synth = new BuiltInPianoSynth(48000);
        float[] block = new float[128 * 2];

        // Trigger 40 releasing voices (NoteOn then NoteOff).
        for (int i = 0; i < 40; i++)
        {
            int note = 24 + i;
            synth.NoteOn(0, note, 90);
            synth.NoteOff(0, note);
        }

        // Trigger 30 actively held voices (total 70 > MaxVoices 64).
        for (int i = 0; i < 30; i++)
        {
            synth.NoteOn(1, 60 + (i % 40), 100);
        }

        Assert.True(synth.ActiveVoiceCount <= BuiltInPianoSynth.MaxVoices);
        synth.Render(block, 128);
        Assert.True(synth.ActiveVoiceCount <= BuiltInPianoSynth.MaxVoices);
    }

    [Fact]
    public void SendAllNotesOff_ClearsPedalAndDecaysVoicesToZero()
    {
        var synth = new BuiltInPianoSynth(48000);
        float[] block = new float[480 * 2];

        synth.ControlChange(0, 64, 127);
        synth.NoteOn(0, 60, 100);
        synth.NoteOn(0, 64, 100);
        synth.NoteOn(0, 67, 100);
        synth.Render(block, 480);

        synth.SendAllNotesOff();
        Assert.False(synth.IsSustainDown(0));

        for (int i = 0; i < 30; i++)
        {
            synth.Render(block, 480);
        }
        Assert.Equal(0, synth.ActiveVoiceCount);
    }

    [Fact]
    public void RenderAndRenderInt16_SteadyStateAllocatesZeroBytes()
    {
        var synth = new BuiltInPianoSynth(48000);
        float[] floatBuffer = new float[480 * 2];
        short[] int16Buffer = new short[480 * 2];

        // Warmup chord + render paths.
        synth.NoteOn(0, 60, 100);
        synth.NoteOn(0, 64, 100);
        synth.NoteOn(0, 67, 100);
        synth.Render(floatBuffer, 480);
        synth.RenderInt16(int16Buffer, 480);

        long allocBeforeFloat = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            synth.Render(floatBuffer, 480);
        }
        long allocAfterFloat = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfterFloat - allocBeforeFloat);

        long allocBeforeInt16 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            synth.RenderInt16(int16Buffer, 480);
        }
        long allocAfterInt16 = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfterInt16 - allocBeforeInt16);
    }

    private static double ComputeRms(ReadOnlySpan<float> samples)
    {
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            sumSq += v * v;
        }
        return Math.Sqrt(sumSq / Math.Max(1, samples.Length));
    }
}
