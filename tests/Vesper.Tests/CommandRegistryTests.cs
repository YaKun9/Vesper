using Vesper.Commands;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class CommandRegistryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vesper-commands-");
    private readonly MemorySettingsStore _settings = new();

    private string FilePath => Path.Combine(_directory.FullName, "commands.json");

    [AvaloniaFact]
    public void InvalidEntriesCannotReplaceBuiltinsOrAuthorizeSiblingTemplates()
    {
        var json = """
            {"commands":[
              {"id":"11111111-1111-1111-1111-111111111111","name":"CLEAR","description":"x","icon":"Eraser","prompt":"x","enabled":true},
              {"id":"22222222-2222-2222-2222-222222222222","name":"dupe","description":"x","icon":"Server","prompt":"x","enabled":true},
              {"id":"33333333-3333-3333-3333-333333333333","name":"dupe","description":"x","icon":"Server","prompt":"x","enabled":false},
              {"id":"44444444-4444-4444-4444-444444444444","name":"unsafe","description":"x","icon":"Server","prompt":"x","enabled":true,"skipApproval":true},
              {"id":"55555555-5555-5555-5555-555555555555","name":"one","name":"two","description":"x","icon":"Server","prompt":"x","enabled":true},
              {"id":"77777777-7777-7777-7777-777777777777","name":"unsafe","description":"x","icon":"Server","prompt":"x","enabled":true},
              {"id":"66666666-6666-6666-6666-666666666666","name":"check","description":"x","icon":"Server","prompt":"/clear $HOME","enabled":true}
            ]}
            """;
        File.WriteAllText(FilePath, json);
        var registry = Load();
        Assert.Equal([1, 2, 3, 4, 5, 6], registry.Snapshot.Issues.Select(issue => issue.Position));
        Assert.False(registry.Snapshot.CanEdit);
        Assert.Equal(AgentSlashExecution.ClearChat, registry.Parse("/CLEAR")!.Command!.Execution);
        Assert.Equal(AppLangResourceKind.SlashUnknownCommand, registry.Parse("/dupe")!.Error);
        Assert.Equal("/check", Assert.Single(registry.Snapshot.Active).Text);
        var command = registry.Parse("/CHECK  details")!;
        Assert.Equal(AgentSlashExecution.Model, command.Command!.Execution);
        Assert.StartsWith("/clear $HOME\n\n", command.CreateModelPrompt(), StringComparison.Ordinal);
        Assert.EndsWith("details", command.CreateModelPrompt(), StringComparison.Ordinal);
        Assert.Equal(json, File.ReadAllText(FilePath));
    }

    [AvaloniaFact]
    public async Task TemplateIdentitySurvivesRenameButNotDeleteAndRecreate()
    {
        var settings = AppSettings.Load(_settings);
        var registry = Load(settings);
        var editor = new CommandSettingsEditor(registry);
        editor.AddCommand.Execute(null);
        var item = editor.Selected!;
        item.Name = "check-api";
        item.Description = "Check API";
        item.Prompt = "my private template";
        editor.TogglePinCommand.Execute(null);
        await editor.SaveCommand.ExecuteAsync(null);
        var command = registry.Parse("/check-api")!.Command!;
        registry.RecordUse(command);
        await settings.FlushPreferencesAsync();
        Assert.DoesNotContain("my private template", _settings.Json, StringComparison.Ordinal);
        Assert.DoesNotContain("check-api", _settings.Json, StringComparison.Ordinal);
        Assert.Null(settings.CredentialRevision);

        editor.Selected!.Name = "api";
        editor.Selected.Enabled = false;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(Load().Parse("/api")!.Command);
        editor.Selected!.Enabled = true;
        await editor.SaveCommand.ExecuteAsync(null);
        var restarted = Load();
        Assert.Equal(command.Id, restarted.Parse("/api")!.Command!.Id);
        Assert.Equal("/api", restarted.GetSuggestions("/")[0].Command.Text);
        Assert.Single(restarted.GetSuggestions("/"), row => row.Command.IsCustom);

        editor.Remove(editor.Selected!);
        editor.AddCommand.Execute(null);
        editor.Selected!.Name = "api";
        editor.Selected.Description = "API";
        editor.Selected.Prompt = "New template";
        await editor.SaveCommand.ExecuteAsync(null);
        await settings.FlushPreferencesAsync();
        restarted = Load();
        Assert.NotEqual(command.Id, restarted.Parse("/api")!.Command!.Id);
        Assert.DoesNotContain(restarted.Parse("/api")!.Command!.Id, restarted.Pinned);
        Assert.False(restarted.GetSuggestions("/")[0].Command.IsCustom);
    }

    [AvaloniaFact]
    public async Task ExternalEditsPreventOverwritesWithoutLosingTheDraftOrPublishedTemplate()
    {
        var registry = Load();
        var editor = new CommandSettingsEditor(registry);
        editor.AddCommand.Execute(null);
        editor.Selected!.Name = "api";
        editor.Selected.Description = "API";
        editor.Selected.Prompt = "Published";
        await editor.SaveCommand.ExecuteAsync(null);
        editor.Selected!.Prompt = "Pending";
        File.WriteAllText(FilePath, "{");
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.True(editor.IsDirty);
        Assert.NotEmpty(editor.Error);
        Assert.Equal("Pending", editor.Selected.Prompt);
        Assert.Equal("Published", registry.Parse("/api")!.CreateModelPrompt());
        editor.Reload();
        Assert.False(editor.CanEdit);
        Assert.NotEmpty(editor.Error);
        Assert.Equal(7, registry.GetSuggestions("/").Length);
        Assert.Equal("{", File.ReadAllText(FilePath));
    }

    public void Dispose() => _directory.Delete(true);

    private CommandRegistry Load(AppSettings? settings = null)
    {
        var registry = new CommandRegistry(FilePath, settings ?? AppSettings.Load(_settings));
        registry.Reload();
        return registry;
    }
}
