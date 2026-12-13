using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>仅做双主机只读盘点与演练。勾选项是用户提供的演练条件，不产生生产授权。</summary>
public sealed partial class MigrationRehearsal : ObservableObject
{
    private readonly AgentConversation _owner;
    private int _start;
    private bool _resetting;

    internal MigrationRehearsal(AgentConversation owner)
    {
        _owner = owner;
    }

    [ObservableProperty]
    public partial ConversationTarget? Source { get; set; }

    [ObservableProperty]
    public partial ConversationTarget? Destination { get; set; }

    [ObservableProperty]
    public partial string Scope { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool BackupChecked { get; set; }

    [ObservableProperty]
    public partial bool IncrementChecked { get; set; }

    public bool HasInventory => Blocker is null && Verified(Source!) && Verified(Destination!);
    public bool CanCompare => HasInventory && BackupChecked;
    public string Status
    {
        get
        {
            if (Blocker is { } blocker)
            {
                return AppLangResources.Get(blocker);
            }
            if (!HasInventory)
            {
                return AppLangResources.Get(WorkspaceMigrationInventory);
            }
            if (!BackupChecked)
            {
                return AppLangResources.Get(WorkspaceMigrationBackup);
            }
            return AppLangResources.Get(IncrementChecked ? WorkspaceMigrationSwitch : WorkspaceMigrationIncrement);
        }
    }

    internal bool HasPair => _owner.Targets.Selected is [var a, var b] && (!a.Terminal.Target.Host.EqualsIgnoreCase(b.Terminal.Target.Host) || a.Terminal.Target.Port != b.Terminal.Target.Port);

    internal AppLangResourceKind? Blocker
    {
        get
        {
            var targets = _owner.Targets.Selected;
            if (!HasPair || Source is null || Destination is null || Source == Destination || !targets.Contains(Source) || !targets.Contains(Destination))
            {
                return WorkspaceMigrationRoles;
            }
            return Scope.IsBlank() ? WorkspaceMigrationPlan : null;
        }
    }

    internal string Instructions
    {
        get
        {
            var source = $"{AppLangResources.Get(WorkspaceMigrationSource)} {Source!.Key}";
            var destination = $"{AppLangResources.Get(WorkspaceMigrationDestination)} {Destination!.Key}";
            return $"{AppLangResources.Get(WorkspaceRehearsal)}\n{source}\n{destination}\n{Scope}\n{Status}\n{AppLangResources.Get(WorkspaceMigrationGuide)}";
        }
    }

    internal void Refresh()
    {
        if (BackupChecked && !HasInventory)
        {
            BackupChecked = false;
            return;
        }
        OnPropertyChanged(nameof(HasInventory));
        OnPropertyChanged(nameof(CanCompare));
        OnPropertyChanged(nameof(Status));
    }

    internal void Reset()
    {
        Source = null;
        Destination = null;
        Scope = string.Empty;
        ResetChecks();
    }

    internal void ResetChecks()
    {
        if (_resetting)
        {
            return;
        }
        _resetting = true;
        _start = _owner.Plan.Evidence.Count;
        BackupChecked = false;
        IncrementChecked = false;
        _resetting = false;
        Refresh();
    }

    partial void OnSourceChanged(ConversationTarget? value) => ResetChecks();

    partial void OnDestinationChanged(ConversationTarget? value) => ResetChecks();

    partial void OnScopeChanged(string value) => ResetChecks();

    partial void OnBackupCheckedChanged(bool value)
    {
        if (!value)
        {
            IncrementChecked = false;
        }
        Refresh();
    }

    partial void OnIncrementCheckedChanged(bool value) => Refresh();

    private bool Verified(ConversationTarget target)
    {
        var identity = TargetIdentity.Capture(target);
        if (identity.Connection is null || target.Manual)
        {
            return false;
        }
        var entries = _owner.Plan.Evidence.Skip(_start).Where(item => item.Stage == WorkStage.Migration);
        var checks = WorkEvidence.LatestChecks(entries, identity);
        return checks.Count > 0 && !checks.ContainsValue(false);
    }
}
