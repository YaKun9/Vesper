using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

public enum WorkStage
{
    Chat,
    Diagnosis,
    Repair,
    Verify,
    Migration,
}

internal readonly record struct WorkCheck(string Tool, string Digest);

public sealed record WorkStageOption(WorkStage Stage, AppLangResourceKind Label, AppLangResourceKind? Hint = null)
{
    public string Title => AppLangResources.Get(Label);
}

public sealed partial class WorkEvidence : ObservableObject
{
    private readonly long _start = Stopwatch.GetTimestamp();

    internal WorkEvidence(Guid turn, string call, WorkStage stage, TargetIdentity? target, string source, string action, AppLangResourceKind policy, WorkCheck? check)
    {
        Turn = turn;
        Call = call;
        Stage = stage;
        Identity = target;
        Check = check;
        Source = source;
        Action = SensitiveDataRedactor.Redact(action);
        Policy = AppLangResources.Get(policy);
    }

    [ObservableProperty]
    public partial string Result { get; internal set; } = AppLangResources.Get(WorkspaceRunning);

    public string Source { get; }
    public string Action { get; }
    public string Policy { get; }
    public Guid Turn { get; }
    public string Call { get; }
    public WorkStage Stage { get; }
    public Guid? Target => Identity?.Binding;
    public bool? Succeeded { get; private set; }

    internal TargetIdentity? Identity { get; }
    internal WorkCheck? Check { get; }

    // 保留完整执行记录。判定时仅用同一代连接、同一工具参数的最后一次检查结果。
    internal static Dictionary<WorkCheck, bool> LatestChecks(IEnumerable<WorkEvidence> entries, TargetIdentity target)
    {
        var results = new Dictionary<WorkCheck, bool>();
        foreach (var item in entries)
        {
            if (item.Identity == target && item.Check is { } key)
            {
                results[key] = item.Succeeded == true;
            }
        }
        return results;
    }

    internal void Finish(bool success, string result)
    {
        Succeeded = success;
        var elapsed = AppLangResources.Format(WorkspaceElapsed, (int)Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
        Result = AppLangResources.Format(WorkspaceEvidenceTime, SensitiveDataRedactor.Redact(result), elapsed);
    }
}

/// <summary>仅使用实际工具结果推进计划。模型的自然语言回复不能代替验证。</summary>
public sealed partial class AgentWorkPlan : ObservableObject
{
    private static readonly WorkStageOption[] _options =
    [
        new(WorkStage.Chat, WorkspaceChat, ChatWorkflow),
        new(WorkStage.Diagnosis, WorkspaceDiagnose, WorkspaceCheck),
        new(WorkStage.Repair, WorkspaceRepair, WorkspaceFix),
        new(WorkStage.Verify, WorkspaceVerify, WorkspaceRetest),
        new(WorkStage.Migration, WorkspaceMigration, WorkspaceRehearsal),
    ];

    private readonly AgentConversation _owner;
    private TaskCompletionSource? _pause;
    private AppLangResourceKind _status = WorkspaceReadyForTask;
    private long _started;
    private int _requests;
    private int _failures;
    private bool _unknown;
    private int _stageStart;
    private bool _ended;
    private int _steps;

    internal AgentWorkPlan(AgentConversation owner)
    {
        _owner = owner;
        Stage = WorkStage.Chat;
        Migration = new MigrationRehearsal(owner);
    }

    public ObservableCollection<WorkEvidence> Evidence { get; } = [];
    public MigrationRehearsal Migration { get; }
    public WorkStage Stage { get; private set; }
    public bool IsMigration => Stage == WorkStage.Migration;
    public bool HasTask => Paused || (HasStarted && !_ended);
    public bool CanPause => !Paused && _owner.CanStopAgent;
    public bool CanChange => _owner.CanChangeModel && !Paused;
    public bool Paused => _pause is not null;
    public string Summary => AppLangResources.Get(Paused ? WorkspacePaused : _status);
    public string Cost => AppLangResources.Format(WorkspaceCost, _steps, _requests);

    [ObservableProperty]
    public partial string Note { get; private set; } = string.Empty;

    internal WorkStageOption CurrentStage => _options.Single(option => option.Stage == Stage);
    internal string Guidance => CurrentStage.Hint is { } hint ? AppLangResources.Get(hint) : string.Empty;
    internal bool AllowsShell => Stage is WorkStage.Chat or WorkStage.Repair;
    internal bool HasStarted => _started != 0;

    internal void SetStage(WorkStage value)
    {
        if (!CanChange || value == Stage)
        {
            return;
        }
        Stage = value;
        _stageStart = Evidence.Count;
        OnPropertyChanged(nameof(Stage));
        OnPropertyChanged(nameof(IsMigration));
        Note = string.Empty;
        SetStatus(WorkspaceReadyForTask);
    }

    internal void BeginTurn(bool continuation)
    {
        if (_ended)
        {
            ResetProgress();
            Migration.ResetChecks();
        }
        if (!continuation && Stage == WorkStage.Chat)
        {
            _started = Stopwatch.GetTimestamp();
            _requests = 0;
            _steps = 0;
            _failures = 0;
        }
        if (_started == 0)
        {
            _started = Stopwatch.GetTimestamp();
        }
        if (Paused || _owner.Targets.Selected.Any(t => t.Manual))
        {
            throw new InvalidOperationException(AppLangResources.Get(WorkspaceResumeCheck));
        }
        if (IsMigration && Migration.Blocker is { } reason)
        {
            throw new InvalidOperationException(AppLangResources.Get(reason));
        }
        Note = string.Empty;
        SetStatus(WorkspaceRunning);
    }

    internal async Task WaitAsync(CancellationToken ct)
    {
        while (_pause is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
    }

    internal void Request()
    {
        CheckBudget();
        _requests++;
        OnPropertyChanged(nameof(Cost));
    }

    internal WorkEvidence Start(Guid turn, string call, TargetIdentity? target, string source, string action, AppLangResourceKind policy, WorkCheck? check = null)
    {
        CheckBudget();
        _steps++;
        var evidence = new WorkEvidence(turn, call, Stage, target, source, action, policy, check);
        Evidence.Add(evidence);
        OnPropertyChanged(nameof(Cost));
        return evidence;
    }

    // 拒绝只记决定，预算用尽也必须能够结束审批。
    internal void Reject(Guid turn, string call, ConversationTarget? target, string source, string action)
    {
        var evidence = new WorkEvidence(turn, call, Stage, target is null ? null : TargetIdentity.Capture(target), source, action, WorkspaceApproval, null);
        evidence.Finish(false, AppLangResources.Get(WorkspaceRejected));
        Evidence.Add(evidence);
    }

    internal void Report(WorkEvidence evidence, bool success, string result, bool unknown = false)
    {
        evidence.Finish(success, result);
        _failures = success ? 0 : _failures + 1;
        _unknown |= unknown;
        Migration.Refresh();
        if (unknown)
        {
            SetStatus(WorkspaceUnknown);
        }
    }

    internal void FinishTurn(HistoryState state)
    {
        if (_unknown)
        {
            SetStatus(WorkspaceUnknown);
            return;
        }
        if (_owner.HasPendingApproval)
        {
            SetStatus(WorkspaceWaiting);
            return;
        }
        if (state != HistoryState.Completed)
        {
            SetStatus(state == HistoryState.Stopped ? WorkspaceStopped : WorkspaceReview);
            return;
        }
        if (Stage == WorkStage.Chat)
        {
            SetStatus(WorkspaceReadyForTask);
            return;
        }
        RefreshEvidence();
    }

    internal void TargetsChanged()
    {
        Migration.ResetChecks();
        RefreshAfterChange();
    }

    internal void TargetChanged(ConversationTarget target)
    {
        // 连接结束通知可能晚于下一次握手。只根据此刻的代际重算，不回放原来的状态。
        if (!target.Released && target.IsSelected)
        {
            Migration.Refresh();
            RefreshAfterChange();
        }
    }

    internal void Pause()
    {
        _pause ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RefreshState();
    }

    internal bool Resume()
    {
        if (_owner.Targets.Selected.Any(t => t.Manual || t.Released || !t.Terminal.AgentConnectionId.HasValue))
        {
            Note = AppLangResources.Get(WorkspaceNotReady);
            return false;
        }
        _pause?.TrySetResult();
        _pause = null;
        Note = string.Empty;
        RefreshState();
        return true;
    }

    internal void End()
    {
        _ended = true;
        ExitMigration();
        Stop();
    }

    internal void Reset()
    {
        ResetProgress();
        ExitMigration();
    }

    internal void Stop()
    {
        _pause?.TrySetCanceled();
        _pause = null;
        SetStatus(_unknown ? WorkspaceUnknown : WorkspaceStopped);
    }

    internal void RefreshState()
    {
        OnPropertyChanged(nameof(HasTask));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(Paused));
        OnPropertyChanged(nameof(CanChange));
        OnPropertyChanged(nameof(Summary));
    }

    internal void ExitMigration()
    {
        Migration.Reset();
        if (IsMigration)
        {
            Stage = WorkStage.Chat;
            _stageStart = Evidence.Count;
            Note = string.Empty;
            OnPropertyChanged(nameof(IsMigration));
        }
    }

    private void RefreshAfterChange()
    {
        if (!_unknown && !_ended && Stage != WorkStage.Chat && _status is WorkspaceReview or WorkspaceDone)
        {
            RefreshEvidence();
        }
    }

    private void RefreshEvidence()
    {
        if (IsMigration)
        {
            // 演练条件也可由用户手动变更，状态由 Migration.Status 单独展示。
            SetStatus(WorkspaceReview);
            return;
        }

        var current = Evidence.Skip(_stageStart).Where(item => item.Stage == Stage).ToArray();
        var missing = new List<string>();
        var changed = false;
        var verified = _owner.Targets.Any;
        foreach (var target in _owner.Targets.Selected)
        {
            var identity = TargetIdentity.Capture(target);
            var checks = WorkEvidence.LatestChecks(current, identity);
            var executed = current.Any(item => item.Identity == identity && !item.Check.HasValue && item.Succeeded == true);
            changed |= executed;
            if (!executed && !checks.ContainsValue(true))
            {
                missing.Add(target.DisplayName);
            }

            if (Stage == WorkStage.Verify)
            {
                var baseline = Evidence.Where(item => item.Stage == WorkStage.Diagnosis && item.Identity == identity && item.Check.HasValue);
                verified &= checks.Count > 0 && !checks.ContainsValue(false) && baseline.All(item => checks.ContainsKey(item.Check!.Value));
            }
        }
        if (Stage == WorkStage.Verify && verified)
        {
            Note = string.Empty;
            SetStatus(WorkspaceDone);
            return;
        }

        var issues = new List<string>();
        if (missing.Count != 0)
        {
            issues.Add(AppLangResources.Format(WorkspaceMissingEvidence, string.Join(", ", missing)));
        }
        if (Stage == WorkStage.Repair && changed)
        {
            issues.Add(AppLangResources.Get(WorkspaceVerifyNeeded));
        }
        if (Stage == WorkStage.Verify)
        {
            issues.Add(AppLangResources.Get(WorkspaceMissingCheck));
        }
        Note = string.Join(Environment.NewLine, issues);
        SetStatus(issues.Count == 0 ? WorkspaceReadyForTask : WorkspaceReview);
    }

    private void ResetProgress()
    {
        _ended = false;
        _steps = 0;
        _pause?.TrySetCanceled();
        _pause = null;
        Evidence.Clear();
        _started = 0;
        _requests = _stageStart = _failures = 0;
        _unknown = false;
        Note = string.Empty;
        SetStatus(WorkspaceReadyForTask);
        OnPropertyChanged(nameof(Cost));
    }

    private void SetStatus(AppLangResourceKind status)
    {
        _status = status;
        RefreshState();
    }

    private void CheckBudget()
    {
        if (_requests >= 48 || _steps >= 96 || _failures >= 3 || (_started != 0 && Stopwatch.GetElapsedTime(_started) >= TimeSpan.FromMinutes(30)))
        {
            Note = AppLangResources.Get(WorkspaceBudget);
            throw new InvalidOperationException(Note);
        }
    }
}
