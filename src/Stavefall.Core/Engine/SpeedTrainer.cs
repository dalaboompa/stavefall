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

    private bool _isEnabled;
    private int _startTempoPercent = MaxTempoPercent, _currentTempoPercent = MaxTempoPercent, _cleanPassCount, _evaluatedPassCount;
    private double _thresholdPercent = DefaultThresholdPercent;
    private double? _lastPassAccuracyPercent;

    /// <summary>Gets a value indicating whether speed training is currently enabled.</summary>
    public bool IsEnabled => _isEnabled;
    /// <summary>Gets the configured starting tempo percentage.</summary>
    public int StartTempoPercent => _startTempoPercent;
    /// <summary>Gets the current tracked tempo percentage.</summary>
    public int CurrentTempoPercent => _currentTempoPercent;
    /// <summary>Gets the required accuracy threshold percentage (1–100) to step up tempo.</summary>
    public double ThresholdPercent => _thresholdPercent;
    /// <summary>Gets the total number of qualifying clean passes that met the accuracy threshold.</summary>
    public int CleanPassCount => _cleanPassCount;
    /// <summary>Gets the total number of evaluated passes while enabled.</summary>
    public int EvaluatedPassCount => _evaluatedPassCount;
    /// <summary>Gets the accuracy percentage recorded on the most recently evaluated pass, if any.</summary>
    public double? LastPassAccuracyPercent => _lastPassAccuracyPercent;

    /// <summary>Configures the speed trainer settings and resets pass counters.</summary>
    public void Configure(bool enabled, double thresholdPercent = DefaultThresholdPercent, int? startTempoPercent = null)
    {
        _isEnabled = enabled;
        _thresholdPercent = double.IsFinite(thresholdPercent) ? Math.Clamp(thresholdPercent, 1.0, 100.0) : DefaultThresholdPercent;
        if (startTempoPercent.HasValue)
        {
            int snapped = (int)Math.Round(startTempoPercent.Value / (double)TempoStepPercent, MidpointRounding.AwayFromZero) * TempoStepPercent;
            _startTempoPercent = _currentTempoPercent = Math.Clamp(snapped, MinTempoPercent, MaxTempoPercent);
        }
        _cleanPassCount = _evaluatedPassCount = 0;
        _lastPassAccuracyPercent = null;
    }

    /// <summary>Synchronizes <see cref="CurrentTempoPercent"/> when tempo is changed externally.</summary>
    public void SyncCurrentTempo(int tempoPercent) => _currentTempoPercent = Math.Clamp(tempoPercent, MinTempoPercent, PracticeEngine.MaxTempoPercent);

    /// <summary>Evaluates a completed loop pass against <see cref="ThresholdPercent"/> using <see cref="CurrentTempoPercent"/>.</summary>
    public bool EvaluatePass(double passAccuracyPercent, int gradedNoteCount, out int nextTempoPercent)
        => EvaluatePass(passAccuracyPercent, gradedNoteCount, _currentTempoPercent, out nextTempoPercent);

    /// <summary>Evaluates a completed loop pass and advances tempo by 5% (up to 100%) when qualifying.</summary>
    public bool EvaluatePass(double passAccuracyPercent, int gradedNoteCount, int currentTempoPercent, out int nextTempoPercent)
    {
        int clampedTempo = Math.Clamp(currentTempoPercent, MinTempoPercent, MaxTempoPercent);
        _currentTempoPercent = clampedTempo;
        if (!_isEnabled || gradedNoteCount <= 0 || !double.IsFinite(passAccuracyPercent))
        {
            nextTempoPercent = clampedTempo;
            return false;
        }
        double clampedAccuracy = Math.Clamp(passAccuracyPercent, 0.0, 100.0);
        _lastPassAccuracyPercent = clampedAccuracy;
        _evaluatedPassCount++;
        if (clampedAccuracy < _thresholdPercent)
        {
            nextTempoPercent = clampedTempo;
            return false;
        }
        _cleanPassCount++;
        if (clampedTempo >= MaxTempoPercent)
        {
            nextTempoPercent = clampedTempo;
            return false;
        }
        int raised = Math.Min(MaxTempoPercent, clampedTempo + TempoStepPercent);
        _currentTempoPercent = nextTempoPercent = raised;
        return raised > clampedTempo;
    }
}
