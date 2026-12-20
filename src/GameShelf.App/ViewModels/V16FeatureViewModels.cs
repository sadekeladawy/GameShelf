using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.App.Converters;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed partial class FitMyTimeCardViewModel : ObservableObject
{
    public FitMyTimeSuggestion Suggestion { get; }
    public Game Game => Suggestion.Game;
    public string GameId => Game.Id;
    public string Title => Game.Title;
    public string PlatformLabel => Game.EffectiveSource;
    public string? CoverImagePath => Game.CoverImagePath;
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverImagePath) && File.Exists(CoverImagePath);
    public string Monogram => GameFormatting.MakeMonogram(Title);
    public string PrimaryReason => Suggestion.PrimaryReason;
    public string? SecondaryReason => Suggestion.SecondaryReason;
    public bool HasSecondaryReason => !string.IsNullOrWhiteSpace(SecondaryReason);
    public string? BadgeText => Suggestion.BadgeText;
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);
    public bool UsuallyPlaysLonger => Suggestion.UsuallyPlaysLonger;
    public SessionEstimateSource EstimateSource => Suggestion.EstimateSource;
    public SessionEstimateConfidence EstimateConfidence => Suggestion.EstimateConfidence;
    public string SourceLabel => Suggestion.SourceLabel;
    public string EstimatedDurationChip => $"~{FitMyTimeService.FormatDurationChip(Suggestion.EstimatedSessionMinutes)}";

    [ObservableProperty] private bool _isSurprisePicked;
    [ObservableProperty] private bool _isRouletteHighlighted;
    [ObservableProperty] private bool _isRouletteWinner;

    public FitMyTimeCardViewModel(FitMyTimeSuggestion suggestion)
    {
        Suggestion = suggestion;
    }
}

public sealed partial class FitMyTimePanelViewModel : ObservableObject
{
    private readonly Random _rng = new();
    private string? _lastSurpriseGameId;

    public ObservableCollection<FitMyTimeCardViewModel> Suggestions { get; } = new();

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isHomeStripOpen;
    [ObservableProperty] private bool _isSurpriseHighlightMode;
    [ObservableProperty] private bool _isHomeCustomInputVisible;
    [ObservableProperty] private int _selectedMinutes = 40;
    [ObservableProperty] private int _lastDurationMinutes = 40;
    [ObservableProperty] private GameMood _selectedMood = GameMood.Any;
    [ObservableProperty] private bool _isCustomMode;
    [ObservableProperty] private string _customMinutesText = string.Empty;
    [ObservableProperty] private string? _guidanceMessage;
    [ObservableProperty] private FitMyTimeCardViewModel? _surprisedCard;

    public bool HasSuggestions => Suggestions.Count > 0;
    public bool HasGuidanceMessage => !string.IsNullOrWhiteSpace(GuidanceMessage);
    public bool ShowHomeCardsGrid => IsHomeStripOpen && !IsSurpriseHighlightMode && HasSuggestions;
    public bool ShowHomeSurpriseCard => IsHomeStripOpen && IsSurpriseHighlightMode && SurprisedCard is not null;

    // v2.0.0 Mood Filter states
    public bool IsMoodAny => SelectedMood == GameMood.Any;
    public bool IsMoodChill => SelectedMood == GameMood.Chill;
    public bool IsMoodStory => SelectedMood == GameMood.Story;
    public bool IsMoodAction => SelectedMood == GameMood.Action;
    public bool IsMoodPodcast => SelectedMood == GameMood.PodcastFriendly;
    public bool IsMoodCoop => SelectedMood == GameMood.CoopMulti;
    public bool HasMoodFilter => SelectedMood != GameMood.Any;
    public string SelectedMoodLabel => FitMyTimeService.FormatMoodLabel(SelectedMood);

    // Modal overlay preset indicators
    public bool IsPreset20 => !IsCustomMode && SelectedMinutes == 20;
    public bool IsPreset40 => !IsCustomMode && SelectedMinutes == 40;
    public bool IsPreset60 => !IsCustomMode && SelectedMinutes == 60;
    public bool IsPreset120 => !IsCustomMode && SelectedMinutes == 120;

    // Inline Home row active chip indicators (only highlighted when strip is actually open on that chip)
    public bool IsHomeChip20Active => IsHomeStripOpen && !IsSurpriseHighlightMode && !IsCustomMode && SelectedMinutes == 20;
    public bool IsHomeChip40Active => IsHomeStripOpen && !IsSurpriseHighlightMode && !IsCustomMode && SelectedMinutes == 40;
    public bool IsHomeChip60Active => IsHomeStripOpen && !IsSurpriseHighlightMode && !IsCustomMode && SelectedMinutes == 60;
    public bool IsHomeChip120Active => IsHomeStripOpen && !IsSurpriseHighlightMode && !IsCustomMode && SelectedMinutes == 120;
    public bool IsHomeCustomActive => IsHomeCustomInputVisible || (IsHomeStripOpen && !IsSurpriseHighlightMode && IsCustomMode);
    public bool IsHomeSurpriseActive => IsHomeStripOpen && IsSurpriseHighlightMode;

    private string MoodSuffix => SelectedMood == GameMood.Any ? string.Empty : $" · {SelectedMoodLabel}";
    public string HeadlineText => $"What fits {FitMyTimeService.FormatDurationChip(SelectedMinutes)}{MoodSuffix}?";
    public string HomeStripHeaderText => IsSurpriseHighlightMode
        ? $"Surprise pick for {FitMyTimeService.FormatDurationChip(SelectedMinutes)}{MoodSuffix}"
        : $"Good fits for {FitMyTimeService.FormatDurationChip(SelectedMinutes)}{MoodSuffix}";

    public event EventHandler<FitMyTimeCardViewModel>? SurprisePicked;

    public void ApplyResult(FitMyTimeResult result)
    {
        SelectedMinutes = result.RequestedMinutes;
        LastDurationMinutes = result.RequestedMinutes;
        GuidanceMessage = result.GuidanceMessage;
        SurprisedCard = null;
        Suggestions.Clear();
        foreach (var s in result.Suggestions)
        {
            Suggestions.Add(new FitMyTimeCardViewModel(s));
        }
        NotifyState();
    }

    public FitMyTimeCardViewModel? PickSurprise()
    {
        if (Suggestions.Count == 0) return null;
        int poolSize = Math.Min(Suggestions.Count, 4);
        var pool = Suggestions.Take(poolSize).ToList();

        if (pool.Count > 1 && !string.IsNullOrWhiteSpace(_lastSurpriseGameId))
        {
            var others = pool.Where(c => !string.Equals(c.GameId, _lastSurpriseGameId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (others.Count > 0) pool = others;
        }

        var chosen = pool[_rng.Next(pool.Count)];
        _lastSurpriseGameId = chosen.GameId;

        foreach (var item in Suggestions)
        {
            item.IsSurprisePicked = ReferenceEquals(item, chosen);
        }

        SurprisedCard = chosen;
        NotifyState();
        SurprisePicked?.Invoke(this, chosen);
        return chosen;
    }

    public void CollapseHomeStrip()
    {
        IsHomeStripOpen = false;
        IsSurpriseHighlightMode = false;
        IsHomeCustomInputVisible = false;
        IsCustomMode = false;
        SurprisedCard = null;
        NotifyState();
    }

    partial void OnSelectedMinutesChanged(int value) => NotifyState();
    partial void OnSelectedMoodChanged(GameMood value) => NotifyState();
    partial void OnIsCustomModeChanged(bool value) => NotifyState();
    partial void OnIsHomeStripOpenChanged(bool value) => NotifyState();
    partial void OnIsSurpriseHighlightModeChanged(bool value) => NotifyState();
    partial void OnIsHomeCustomInputVisibleChanged(bool value) => NotifyState();
    partial void OnSurprisedCardChanged(FitMyTimeCardViewModel? value) => NotifyState();

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasSuggestions));
        OnPropertyChanged(nameof(HasGuidanceMessage));
        OnPropertyChanged(nameof(ShowHomeCardsGrid));
        OnPropertyChanged(nameof(ShowHomeSurpriseCard));
        OnPropertyChanged(nameof(IsMoodAny));
        OnPropertyChanged(nameof(IsMoodChill));
        OnPropertyChanged(nameof(IsMoodStory));
        OnPropertyChanged(nameof(IsMoodAction));
        OnPropertyChanged(nameof(IsMoodPodcast));
        OnPropertyChanged(nameof(IsMoodCoop));
        OnPropertyChanged(nameof(HasMoodFilter));
        OnPropertyChanged(nameof(SelectedMoodLabel));
        OnPropertyChanged(nameof(IsPreset20));
        OnPropertyChanged(nameof(IsPreset40));
        OnPropertyChanged(nameof(IsPreset60));
        OnPropertyChanged(nameof(IsPreset120));
        OnPropertyChanged(nameof(IsHomeChip20Active));
        OnPropertyChanged(nameof(IsHomeChip40Active));
        OnPropertyChanged(nameof(IsHomeChip60Active));
        OnPropertyChanged(nameof(IsHomeChip120Active));
        OnPropertyChanged(nameof(IsHomeCustomActive));
        OnPropertyChanged(nameof(IsHomeSurpriseActive));
        OnPropertyChanged(nameof(HeadlineText));
        OnPropertyChanged(nameof(HomeStripHeaderText));
    }
}

public sealed partial class DecisionRouletteViewModel : ObservableObject
{
    private readonly Random _rng = new();
    private string? _lastWinnerId;

    public ObservableCollection<FitMyTimeCardViewModel> Candidates { get; } = new();

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isSpinning;
    [ObservableProperty] private int _highlightedIndex = -1;
    [ObservableProperty] private FitMyTimeCardViewModel? _winner;
    [ObservableProperty] private string _subtitleText = "Shortlisted for your time & mood";

    public bool HasCandidates => Candidates.Count > 0;
    public bool HasWinner => Winner is not null && !IsSpinning;
    public bool CanSpin => Candidates.Count > 0 && !IsSpinning;
    public string SpinButtonLabel => Winner is null ? "Spin" : "Spin again";

    public event EventHandler<int>? SpinRequested;

    public void OpenWithCandidates(IEnumerable<FitMyTimeSuggestion> suggestions, int requestedMinutes, GameMood mood)
    {
        Candidates.Clear();
        foreach (var s in suggestions.Take(6))
        {
            Candidates.Add(new FitMyTimeCardViewModel(s));
        }

        string moodPart = mood == GameMood.Any ? string.Empty : $" · {FitMyTimeService.FormatMoodLabel(mood)}";
        SubtitleText = $"Top {Candidates.Count} picks for {FitMyTimeService.FormatDurationChip(requestedMinutes)}{moodPart}";
        Winner = null;
        HighlightedIndex = -1;
        IsSpinning = false;
        IsOpen = Candidates.Count > 0;
        NotifyState();

        if (IsOpen)
        {
            RequestSpin();
        }
    }

    public int PickWinnerIndex(Random? rngOverride = null)
    {
        if (Candidates.Count == 0) return -1;
        if (Candidates.Count == 1) return 0;

        var rng = rngOverride ?? _rng;
        var eligible = new List<int>(Candidates.Count);
        for (int i = 0; i < Candidates.Count; i++)
        {
            if (!string.Equals(Candidates[i].GameId, _lastWinnerId, StringComparison.OrdinalIgnoreCase))
            {
                eligible.Add(i);
            }
        }
        if (eligible.Count == 0)
        {
            for (int i = 0; i < Candidates.Count; i++) eligible.Add(i);
        }

        return eligible[rng.Next(eligible.Count)];
    }

    public void RequestSpin()
    {
        if (Candidates.Count == 0 || IsSpinning) return;
        Winner = null;
        int targetIndex = PickWinnerIndex();
        IsSpinning = true;
        foreach (var c in Candidates)
        {
            c.IsRouletteWinner = false;
            c.IsRouletteHighlighted = false;
        }
        NotifyState();
        SpinRequested?.Invoke(this, targetIndex);
    }

    public void SetHighlightedIndex(int index)
    {
        HighlightedIndex = index;
        for (int i = 0; i < Candidates.Count; i++)
        {
            Candidates[i].IsRouletteHighlighted = i == index;
        }
    }

    public FitMyTimeCardViewModel? CompleteSpin(int winnerIndex)
    {
        IsSpinning = false;
        if (winnerIndex < 0 || winnerIndex >= Candidates.Count)
        {
            NotifyState();
            return null;
        }

        HighlightedIndex = winnerIndex;
        var chosen = Candidates[winnerIndex];
        _lastWinnerId = chosen.GameId;

        for (int i = 0; i < Candidates.Count; i++)
        {
            Candidates[i].IsRouletteHighlighted = i == winnerIndex;
            Candidates[i].IsRouletteWinner = i == winnerIndex;
        }

        Winner = chosen;
        NotifyState();
        return chosen;
    }

    public void Close()
    {
        IsOpen = false;
        IsSpinning = false;
        HighlightedIndex = -1;
        Winner = null;
        Candidates.Clear();
        NotifyState();
    }

    partial void OnIsOpenChanged(bool value) => NotifyState();
    partial void OnIsSpinningChanged(bool value) => NotifyState();
    partial void OnWinnerChanged(FitMyTimeCardViewModel? value) => NotifyState();

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasCandidates));
        OnPropertyChanged(nameof(HasWinner));
        OnPropertyChanged(nameof(CanSpin));
        OnPropertyChanged(nameof(SpinButtonLabel));
    }
}

public sealed partial class PlayBudgetReminderViewModel : ObservableObject
{
    [ObservableProperty] private PlayBudgetReminderEvent? _activeReminder;

    public bool IsVisible => ActiveReminder is not null;
    public string Headline => ActiveReminder?.Headline ?? string.Empty;
    public string Message => ActiveReminder?.Message ?? string.Empty;
    public string? StopPointHint => ActiveReminder?.StopPointHint;
    public bool HasStopPointHint => !string.IsNullOrWhiteSpace(StopPointHint);

    public void Show(PlayBudgetReminderEvent reminder)
    {
        ActiveReminder = reminder;
        NotifyAll();
    }

    public void Clear()
    {
        ActiveReminder = null;
        NotifyAll();
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(StopPointHint));
        OnPropertyChanged(nameof(HasStopPointHint));
    }
}

public sealed class CrashIncidentItemViewModel
{
    public CrashReport Report { get; }
    public CrashIncidentDetails Details { get; }
    public string DateLabel => Report.OccurredAtUtc.ToLocalTime().ToString("MMM d, yyyy · h:mm tt", CultureInfo.CurrentCulture);
    public string Title => string.IsNullOrWhiteSpace(Details.PrimaryTitle) ? "Unexpected exit" : Details.PrimaryTitle;
    public string Summary => Details.PlainSummary;
    public string ConfidenceLabel => Report.Confidence.ToString();
    public string TechnicalLine { get; }
    public bool HasTechnicalLine => !string.IsNullOrWhiteSpace(TechnicalLine);

    public CrashIncidentItemViewModel(CrashReport report)
    {
        Report = report;
        Details = CrashDoctorService.ParseDetails(report);

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(report.ExceptionCode)) parts.Add(report.ExceptionCode);
        else if (report.ExitCode.HasValue) parts.Add($"Exit {report.ExitCode.Value}");
        if (!string.IsNullOrWhiteSpace(report.FaultingModule)) parts.Add(report.FaultingModule);
        if (Details.LaunchFailureWin32Code.HasValue) parts.Add($"Win32 {Details.LaunchFailureWin32Code.Value}");
        TechnicalLine = string.Join("  ·  ", parts);
    }
}

public sealed partial class CrashDoctorCardViewModel : ObservableObject
{
    [ObservableProperty] private CrashReport? _report;
    [ObservableProperty] private CrashIncidentDetails? _details;
    [ObservableProperty] private Game? _game;
    [ObservableProperty] private bool _isDetailsExpanded;
    [ObservableProperty] private string? _actionFeedbackText;

    public ObservableCollection<CrashActionSuggestion> PrimaryActions { get; } = new();
    public ObservableCollection<CrashCauseAssessment> AllCauses { get; } = new();

    public bool IsVisible => Report is not null && Details is not null;
    public string Headline => Game is not null ? $"{Game.Title} closed unexpectedly" : "Game closed unexpectedly";
    public string PrimaryCauseTitle => Details?.PrimaryTitle ?? string.Empty;
    public string MainExplanation => Details?.PlainSummary ?? string.Empty;
    public string ConfidenceLabel => Report is not null ? $"{Report.Confidence} confidence" : string.Empty;
    public string ConfidenceShort => Report?.Confidence.ToString() ?? "Possible";
    public bool HasPrimaryActions => PrimaryActions.Count > 0;
    public bool HasMultipleCauses => AllCauses.Count > 1;
    public bool HasActionFeedback => !string.IsNullOrWhiteSpace(ActionFeedbackText);
    public string DetailsToggleLabel => IsDetailsExpanded ? "Hide details" : "Details";
    public string TechnicalFactsText { get; private set; } = string.Empty;

    public Brush ConfidenceBrush => Report?.Confidence switch
    {
        CrashConfidence.High => CreateBrush(0xFF, 0x8A, 0x5C),
        CrashConfidence.Likely => CreateBrush(0xF5, 0xB8, 0x41),
        _ => CreateBrush(0x9A, 0xA6, 0xB8)
    };

    public void Show(Game game, CrashReport report, CrashIncidentDetails details)
    {
        Game = game;
        Report = report;
        Details = details;
        IsDetailsExpanded = false;
        ActionFeedbackText = null;

        PrimaryActions.Clear();
        foreach (var act in details.RecommendedActions.Take(2))
        {
            PrimaryActions.Add(act);
        }

        AllCauses.Clear();
        foreach (var c in details.AllCauses)
        {
            AllCauses.Add(c);
        }

        TechnicalFactsText = BuildTechnicalFacts(report, details);
        NotifyAll();
    }

    public void Clear()
    {
        Game = null;
        Report = null;
        Details = null;
        IsDetailsExpanded = false;
        ActionFeedbackText = null;
        PrimaryActions.Clear();
        AllCauses.Clear();
        TechnicalFactsText = string.Empty;
        NotifyAll();
    }

    partial void OnIsDetailsExpandedChanged(bool value) => OnPropertyChanged(nameof(DetailsToggleLabel));
    partial void OnActionFeedbackTextChanged(string? value) => OnPropertyChanged(nameof(HasActionFeedback));

    private static string BuildTechnicalFacts(CrashReport report, CrashIncidentDetails details)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Time: {report.OccurredAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        if (!string.IsNullOrWhiteSpace(details.ExecutablePath))
            sb.AppendLine($"Executable: {details.ExecutablePath} ({(details.ExecutableExists ? "found" : "missing")})");
        if (report.ExitCode.HasValue)
            sb.AppendLine($"Exit code: {report.ExitCode.Value} ({CrashDoctorService.FormatHexCode(report.ExitCode.Value)})");
        if (!string.IsNullOrWhiteSpace(report.ExceptionCode))
            sb.AppendLine($"Exception code: {report.ExceptionCode}");
        if (!string.IsNullOrWhiteSpace(report.FaultingModule))
            sb.AppendLine($"Faulting module: {report.FaultingModule}");
        if (details.EventId.HasValue)
            sb.AppendLine($"Windows Event Log ID: {details.EventId.Value}");
        if (details.LaunchFailureWin32Code.HasValue)
            sb.AppendLine($"Win32 launch error: {details.LaunchFailureWin32Code.Value}");
        if (!string.IsNullOrWhiteSpace(details.BitnessHint))
            sb.AppendLine($"Architecture: {details.BitnessHint}");
        if (details.RequiresElevation)
            sb.AppendLine($"Requires admin manifest: Yes (Launcher elevated: {(details.LauncherIsElevated ? "Yes" : "No")})");
        if (details.HasZoneIdentifier)
            sb.AppendLine("Mark-of-the-Web (Zone.Identifier): Present");
        if (details.MissingRuntimeDlls.Count > 0)
            sb.AppendLine($"Missing runtime DLLs: {string.Join(", ", details.MissingRuntimeDlls)}");
        if (details.FreeDiskSpaceBytes.HasValue)
            sb.AppendLine($"Drive {details.DriveName} free space: {GameFormatting.FormatBytes(details.FreeDiskSpaceBytes.Value)}");
        return sb.ToString().TrimEnd();
    }

    private static Brush CreateBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(PrimaryCauseTitle));
        OnPropertyChanged(nameof(MainExplanation));
        OnPropertyChanged(nameof(ConfidenceLabel));
        OnPropertyChanged(nameof(ConfidenceShort));
        OnPropertyChanged(nameof(ConfidenceBrush));
        OnPropertyChanged(nameof(HasPrimaryActions));
        OnPropertyChanged(nameof(HasMultipleCauses));
        OnPropertyChanged(nameof(HasActionFeedback));
        OnPropertyChanged(nameof(DetailsToggleLabel));
        OnPropertyChanged(nameof(TechnicalFactsText));
    }
}
