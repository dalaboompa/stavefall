namespace Stavefall.Core.Engine;

/// <summary>Manages progressive section tempo advancement when loop passes meet an accuracy threshold.</summary>
public sealed class SpeedTrainer
{
    /// <summary>Minimum allowed tempo percentage (25%).</summary>
    public const int MinTempoPercent = 25;
    /// <summary>Maximum tempo percentage attainable through automatic speed training (100%).</summary>
    public const int MaxTempoPercent = 100;
    /// <summary>Tempo increment applied after each qualifying clean loop pass (5%).</summary>
    public const int TempoStepPercent = 5;
    /// <summary>Default accuracy threshold percentage required to advance tempo (90%).</summary>
    public const double DefaultThresholdPercent = 90.0;

    /// <summary>Gets a value indicating whether speed training is currently enabled.</summary>
    public bool IsEnabled
    {
        get; private set;
    }
    /// <summary>Gets the configured starting tempo percentage.</summary>
    public int StartTempoPercent { get; private set; } = MaxTempoPercent;
    /// <summary>Gets the current tracked tempo percentage.</summary>
    public int CurrentTempoPercent { get; private set; } = MaxTempoPercent;
    /// <summary>Gets the required accuracy threshold percentage (1–100) to step up tempo.</summary>
    public double ThresholdPercent { get; private set; } = DefaultThresholdPercent;
    /// <summary>Gets the total number of qualifying clean passes that met the accuracy threshold.</summary>
    public int CleanPassCount
    {
        get; private set;
    }
    /// <summary>Gets the total number of evaluated passes while enabled.</summary>
    public int EvaluatedPassCount
    {
        get; private set;
    }
    /// <summary>Gets the accuracy percentage recorded on the most recently evaluated pass, if any.</summary>
    public double? LastPassAccuracyPercent
    {
        get; private set;
    }

    /// <summary>Configures the speed trainer settings and resets pass counters.</summary>
    public void Configure(bool enabled, double thresholdPercent = DefaultThresholdPercent, int? startTempoPercent = null)
    {
        IsEnabled = enabled;
        ThresholdPercent = double.IsFinite(thresholdPercent) ? Math.Clamp(thresholdPercent, 1.0, 100.0) : DefaultThresholdPercent;
        if (startTempoPercent.HasValue)
        {
            int snapped = (int)Math.Round(startTempoPercent.Value / (double)TempoStepPercent, MidpointRounding.AwayFromZero) * TempoStepPercent;
            StartTempoPercent = CurrentTempoPercent = Math.Clamp(snapped, MinTempoPercent, MaxTempoPercent);
        }

        CleanPassCount = 0;
        EvaluatedPassCount = 0;
        LastPassAccuracyPercent = null;
    }

    /// <summary>Synchronizes <see cref="CurrentTempoPercent"/> when tempo is changed externally.</summary>
    public void SyncCurrentTempo(int tempoPercent) => CurrentTempoPercent = Math.Clamp(tempoPercent, MinTempoPercent, 150);

    /// <summary>Evaluates a completed loop pass against <see cref="ThresholdPercent"/> using <see cref="CurrentTempoPercent"/>.</summary>
    public bool EvaluatePass(double passAccuracyPercent, int gradedNoteCount, out int nextTempoPercent)
        => EvaluatePass(passAccuracyPercent, gradedNoteCount, CurrentTempoPercent, out nextTempoPercent);

    /// <summary>Evaluates a completed loop pass and advances tempo by 5% (up to 100%) when qualifying.</summary>
    public bool EvaluatePass(double passAccuracyPercent, int gradedNoteCount, int currentTempoPercent, out int nextTempoPercent)
    {
        CurrentTempoPercent = currentTempoPercent;
        if (!IsEnabled || gradedNoteCount <= 0 || !double.IsFinite(passAccuracyPercent))
        {
            nextTempoPercent = currentTempoPercent;
            return false;
        }

        double clamped = Math.Clamp(passAccuracyPercent, 0.0, 100.0);
        LastPassAccuracyPercent = clamped;
        EvaluatedPassCount++;
        if (clamped < ThresholdPercent)
        {
            nextTempoPercent = currentTempoPercent;
            return false;
        }

        CleanPassCount++;
        if (currentTempoPercent >= MaxTempoPercent)
        {
            nextTempoPercent = currentTempoPercent;
            return false;
        }

        int raised = Math.Min(MaxTempoPercent, currentTempoPercent + TempoStepPercent);
        CurrentTempoPercent = raised;
        nextTempoPercent = raised;
        return raised > currentTempoPercent;
    }
}
