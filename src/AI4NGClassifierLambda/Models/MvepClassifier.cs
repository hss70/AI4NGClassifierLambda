namespace AI4NGClassifierLambda.Models;

/// <summary>Completed MVEP model and training metrics. IDs are 64-bit integers.</summary>
public sealed record MvepClassifier(
    long ClassifierId,
    long SessionId,
    string SessionName,
    long Timestamp,
    string Paradigm,
    int SchemaVersion,
    string AlgorithmVersion,
    MvepParameters Parameters,
    MvepMetrics Metrics)
{
    public string Status => "Ready";
}

/// <summary>Schema version 1 training configuration and coefficients.</summary>
public sealed record MvepParameters(
    int[] Channels,
    double[] Weights,
    int CType,
    double Fs,
    int[] EegColumns,
    int TriggerColumn,
    int StimBase,
    int CueBase,
    int LabelColumn,
    int[]? TargetOrder,
    double TrialGapSeconds,
    int FlashesPerStimulus,
    int AveragingCount,
    int NumBestChannels,
    bool FilterAcrossChannels,
    bool KaiserOnlyResample);

/// <summary>Leave-one-out binary accuracy is a fraction between zero and one.</summary>
public sealed record MvepMetrics(
    double BinaryLooAccuracy,
    double[] LooPerChannel,
    int Selections,
    int[] TargetsUsed);
