using OpenBoard.Core;
using Xunit;

namespace OpenBoard.Core.Tests;

public class StoreTests
{
    [Fact]
    public void CreatesProjectWithDefaultLanes()
    {
        using var temp = new TempStore();
        var project = temp.Store.CreateProject("Personal Website");
        Assert.Equal("Personal Website", project.Name);
        Assert.False(string.IsNullOrEmpty(project.Key));
        var lanes = temp.Store.Lanes(project.Id);
        Assert.Equal(TaskStatus.Backlog, lanes[0].Status);
        Assert.Contains(lanes, lane => lane.Status == TaskStatus.Done);
    }

    [Fact]
    public void TaskRoundTripsEveryField()
    {
        using var temp = new TempStore();
        var project = temp.Store.CreateProject("Web");
        var lane = temp.Store.Lanes(project.Id).First(lane => lane.Status == TaskStatus.Todo);
        var task = temp.Store.CreateTask(lane.Id, "Fix it", false);
        var edited = temp.Store.UpdateTask(task with
        {
            Notes = "**bold**", Priority = Priority.Urgent, Kind = TaskKind.Bug, DueDate = "2026-12-01",
        });
        Assert.Equal(Priority.Urgent, edited.Priority);
        Assert.Equal(TaskKind.Bug, edited.Kind);
        Assert.Equal("2026-12-01", edited.DueDate);
        var loaded = temp.Store.Tasks(project.Id).Single();
        Assert.True(loaded.Same(edited));
        Assert.NotEmpty(temp.Store.TaskHistory(task.Id));
    }

    [Fact]
    public void AgentsClaimAndThePanelReleases()
    {
        using var temp = new TempStore();
        var project = temp.Store.CreateProject("Web");
        var lane = temp.Store.Lanes(project.Id).First(lane => lane.Status == TaskStatus.Todo);
        var task = temp.Store.CreateTask(lane.Id, "Fix it", false);
        Assert.Equal(("", AgentSession.None), (task.Agent, task.AgentSession));

        var claimed = temp.Store.ClaimTask(task.Id, "claude");
        Assert.Equal(("claude", AgentSession.Working, TaskStatus.Doing), (claimed.Agent, claimed.AgentSession, claimed.Status));
        var refused = Assert.Throws<CoreException>(() => temp.Store.ClaimTask(task.Id, "codex"));
        Assert.Contains("held by claude", refused.Message);

        // Saving the task from the app leaves the claim alone, and the empty session reads back as None.
        var saved = temp.Store.UpdateTask(claimed with { Title = "Fix it now", AgentSession = AgentSession.None });
        Assert.Equal(AgentSession.Working, saved.AgentSession);
        Assert.Equal(AgentSession.Blocked, temp.Store.SetAgentSession(task.Id, AgentSession.Blocked).AgentSession);

        var released = temp.Store.ReleaseTask(task.Id);
        Assert.Equal(("claude", AgentSession.Idle), (released.Agent, released.AgentSession));
        Assert.True(released.Same(temp.Store.Tasks(project.Id).Single()));
    }

    [Fact]
    public void ErrorsCarryKindAndMessage()
    {
        using var temp = new TempStore();
        var error = Assert.Throws<CoreException>(() => temp.Store.CreateTask("no-such-lane", "x", false));
        Assert.Equal(CoreErrorKind.NotFound, error.Kind);
        Assert.Equal("That item no longer exists.", error.UserMessage);
        var invalid = Assert.Throws<CoreException>(() => temp.Store.CreateProject("   "));
        Assert.Equal(CoreErrorKind.InvalidInput, invalid.Kind);
    }

    [Fact]
    public void ImportsTheSampleData()
    {
        using var temp = new TempStore();
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "sample-data.json"));
        var summary = temp.Store.ImportJson(json, ImportMode.Replace);
        Assert.Equal(5u, summary.Projects);
        Assert.True(summary.Tasks > 0);
        var exported = temp.Store.ExportJson();
        using var other = new TempStore();
        Assert.Equal(summary.Tasks, other.Store.ImportJson(exported, ImportMode.Merge).Tasks);
    }

    [Fact]
    public void SearchFindsAcrossProjects()
    {
        using var temp = new TempStore(seeded: true);
        var results = temp.Store.Search("redirect", 40);
        Assert.Single(results.Tasks);
        Assert.Contains(temp.Store.Search("web", 40).Projects, project => project.Key == "WEB");
    }

    [Fact]
    public void DataVersionMovesWhenAnotherConnectionWrites()
    {
        using var temp = new TempStore(seeded: true);
        var before = temp.Store.DataVersion();
        using (var agent = ProjectStore.Open(temp.Path))
        {
            var project = agent.Projects(false)[0];
            agent.CreateTask(agent.Lanes(project.Id)[1].Id, "From an agent", false);
        }
        Assert.NotEqual(before, temp.Store.DataVersion());
    }

    [Fact]
    public void GuideAndDefaultPathAreAvailable()
    {
        Assert.Contains("openboard", ProjectStore.AgentGuide());
        Assert.EndsWith("OpenBoard.sqlite", ProjectStore.DefaultPath());
    }

    [Fact]
    public void SeedDataMatchesTheMacApp()
    {
        using var temp = new TempStore(seeded: true);
        var projects = temp.Store.Projects(false);
        Assert.Equal(new[] { "WEB", "READ", "HOME" }, projects.Select(project => project.Key));
        var web = projects[0];
        Assert.Equal(2, temp.Store.Pins(web.Id).Count);
        Assert.Contains(temp.Store.Lanes(web.Id), lane => lane.Name == "Review");
        Assert.Equal(ThemeMode.Dark, projects[2].ThemeMode);
        SeedData.FillIfEmpty(temp.Store);
        Assert.Equal(3, temp.Store.Projects(true).Count);
    }

    [Fact]
    public void UpdateTaskFromKeepsConcurrentEditsToOtherFields()
    {
        using var temp = new TempStore(seeded: true);
        var project = temp.Store.Projects(false)[0];
        var original = temp.Store.Tasks(project.Id)[0];

        using (var agent = ProjectStore.Open(temp.Path))
        {
            agent.UpdateTask(original with { Priority = Priority.Urgent, DueDate = "2026-12-31" });
        }

        var patched = temp.Store.UpdateTaskFrom(original, original with { Title = "Edited from UI" });
        Assert.Equal("Edited from UI", patched.Title);
        Assert.Equal(Priority.Urgent, patched.Priority);
        Assert.Equal("2026-12-31", patched.DueDate);
    }

    [Fact]
    public void LocalTaskIndexesAndCachesStayConsistentAcrossMutations()
    {
        using var temp = new TempStore();
        var project = temp.Store.CreateProject("Perf");
        var lanes = temp.Store.Lanes(project.Id);
        var todo = lanes.First(l => l.Status == TaskStatus.Todo);
        var doing = lanes.First(l => l.Status == TaskStatus.Doing);
        var label = temp.Store.CreateLabel(project.Id, "Fast", "teal");
        var module = temp.Store.CreateModule(project.Id, "Core", "");
        var model = temp.Model();
        model.Destination = Destination.Project(project.Id);

        var draft = new TaskDraft
        {
            ProjectId = project.Id,
            LaneId = todo.Id,
            Title = "Indexed card",
            Notes = "Body",
            Kind = TaskKind.Feature,
            Priority = Priority.High,
            DueDate = "2026-11-20",
            ModuleId = module.Id,
            LabelIds = new HashSet<string> { label.Id },
        };
        Assert.True(model.Create(draft));
        var created = Assert.Single(model.Tasks);
        Assert.Single(model.TasksInModule(module));
        Assert.Single(model.TasksWithLabel(label));
        Assert.Single(model.VisibleTasks(todo));

        model.SelectedTaskId = created.Id;
        Assert.Equal(created.Id, model.SelectedTask?.Id);

        // Move updates local indexes and VisibleTasks caches without reloading.
        model.MoveTask(created.Id, doing, 0);
        Assert.Empty(model.VisibleTasks(todo));
        Assert.Single(model.VisibleTasks(doing));
        Assert.Equal(doing.Id, model.FindTaskById(created.Id)?.LaneId);

        // Subtask progress and SubtasksOf track parent/child edits.
        Assert.True(model.AddSubtask(created, "Child 1"));
        Assert.Single(model.SubtasksOf(created));
        Assert.Equal((0, 1), model.SubtaskProgress(created));
    }
}
