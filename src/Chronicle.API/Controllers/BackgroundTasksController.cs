using Chronicle.Data;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using Cronos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.API.Controllers;

[ApiController]
[Route("api/v1/background-tasks")]
[Authorize]
public class BackgroundTasksController : ControllerBase
{
    private readonly ChronicleDbContext _db;
    private readonly ITaskSchedulerService _scheduler;
    private readonly IPluginRegistry _pluginRegistry;
    // Every real IScheduledTask registered in DI -- used to tell a genuinely triggerable task
    // apart from a background_tasks row that exists purely for status display (see IsRunnable
    // below). Distinct from _scheduler: that's the runner, this is the registry of what it can run.
    private readonly HashSet<string> _registeredTaskIds;
    private readonly Dictionary<string, bool> _exclusiveSystemTasks;
    private readonly ITaskPriorityGate _gate;

    public BackgroundTasksController(
        ChronicleDbContext db,
        ITaskSchedulerService scheduler,
        IPluginRegistry pluginRegistry,
        IEnumerable<IScheduledTask> registeredTasks,
        ITaskPriorityGate gate)
    {
        _db        = db;
        _scheduler = scheduler;
        _pluginRegistry = pluginRegistry;
        _gate = gate;
        var tasks = registeredTasks.ToList();
        _registeredTaskIds = tasks.Select(t => t.TaskId).ToHashSet();
        _exclusiveSystemTasks = tasks.ToDictionary(t => t.TaskId, t => t.Exclusive);
    }

    /// <summary>Returns all registered background tasks with live status and plugin branding.</summary>
    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var rows = await _db.BackgroundTasks
            .Include(t => t.Plugin)
            .OrderBy(t => t.DisplayName)
            .ToListAsync();

        var order = (await _gate.GetOrderAsync()).ToList();
        var waiting = _gate.WaitingFor();
        var names = rows.ToDictionary(r => r.TaskId, r => r.DisplayName);
        int PriorityOf(string id) { var i = order.IndexOf(id); return i < 0 ? order.Count + 1 : i + 1; }
        bool IsExclusive(Chronicle.Core.Models.BackgroundTask r) => r.PluginId is null
            ? _exclusiveSystemTasks.GetValueOrDefault(r.TaskId)
            : TaskPriorityGate.IsExclusivePluginTask(r.TaskId.Contains(':') ? r.TaskId[(r.TaskId.IndexOf(':') + 1)..] : r.TaskId);

        var dtos = rows.Select(r => new BackgroundTaskDto(
            TaskId:           r.TaskId,
            DisplayName:      r.DisplayName,
            Description:      r.Description,
            CronExpression:   r.CronExpression,
            IsEnabled:        r.IsEnabled,
            IsRunning:        _scheduler.IsRunning(r.TaskId),
            LastRunAt:        r.LastRunAt,
            LastRunSucceeded: r.LastRunSucceeded,
            LastErrorMessage: r.LastErrorMessage,
            NextRunAt:        r.NextRunAt,
            PluginId:         r.PluginId,
            PluginName:       r.Plugin?.Name,
            PluginIconUrl:    r.Plugin?.IconUrl,
            BrandColorLight:  r.Plugin?.BrandColorLight,
            BrandColorDark:   r.Plugin?.BrandColorDark,
            Schedulable:      r.Schedulable,
            // Mirrors TaskSchedulerService.TriggerNowAsync's own validity check, since that's
            // the actual authority on whether Run Now will work: a PLUGIN-owned row (PluginId
            // != null, e.g. Fanart.tv's "Fetch Missing Artwork") is routed to the plugin
            // directly and was never in the DI-registered IScheduledTask collection to begin
            // with, so checking that set alone (as an earlier version of this fix did) wrongly
            // hid Run Now for every plugin task in the dashboard.
            //
            // For a plugin row, checking r.Plugin (not just r.PluginId) -- already loaded by
            // this query's own .Include(t => t.Plugin) above, so this costs nothing extra --
            // catches the same staleness this session already found and fixed once for
            // GetEnrichmentRecordsAsync: uninstalling a plugin never deletes its background_tasks
            // rows, so PluginId alone can't tell a live plugin task apart from a leftover one
            // whose plugin is long gone. A row for a genuinely-uninstalled plugin would
            // otherwise show a working Run Now that silently no-ops (PluginTaskRunner's provider
            // lookup just logs a warning and returns -- no exception -- so the run gets recorded
            // as a false "succeeded").
            //
            // A row with no PluginId is a "system" task and IS gated on being in the registered
            // IScheduledTask set -- false only for a row that exists purely to surface an
            // otherwise-invisible event-triggered activity in this same UI (fires on an edit/
            // rating/watch, not on a schedule) and has no IScheduledTask backing it at all, so
            // Run Now would always fail with TASK_NOT_FOUND. Deliberately NOT the same signal
            // as IsEnabled/Schedulable: several genuinely runnable tasks (e.g. a disabled plugin
            // sync) are IsEnabled=false and/or Schedulable=false too.
            //
            // A plugin row additionally needs an actual handler: either one of PluginTaskRunner's
            // well-known task IDs, or a matching IPluginTask discovered in the plugin's loaded
            // assembly. Before this check existed, ANY row for an installed plugin reported
            // runnable regardless -- PluginTaskRunner's default case for an unhandled custom
            // task_id just logs a warning and returns (no exception), so Run Now recorded a false
            // "succeeded" for a task that never actually did anything.
            IsRunnable:       r.PluginId is not null
                                  ? r.Plugin is not null && IsPluginTaskRunnable(r.PluginId, r.TaskId)
                                  : _registeredTaskIds.Contains(r.TaskId),
            RunConfirmation:  r.RunConfirmationTitle is not null
                ? new BackgroundTaskRunConfirmationDto(r.RunConfirmationTitle, r.RunConfirmationMessage ?? string.Empty)
                : null,
            PluginIntegrityBlockedAt: r.Plugin?.IntegrityBlockedAt,
            Priority:         PriorityOf(r.TaskId),
            Exclusive:        IsExclusive(r),
            WaitingFor:       waiting.TryGetValue(r.TaskId, out var blocker) ? names.GetValueOrDefault(blocker, blocker) : null
        ));

        return Ok(new { success = true, data = dtos });
    }

    /// <summary>Updates a task's schedule and/or enabled state.</summary>
    [HttpPatch("{id}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Update(string id, [FromBody] UpdateBackgroundTaskRequest body)
    {
        var row = await _db.BackgroundTasks.FindAsync(id);
        if (row is null)
            return NotFound(new
            {
                success = false,
                error = new { code = "TASK_NOT_FOUND", message = $"No background task with ID '{id}' was found." }
            });

        if (body.CronExpression is not null)
        {
            if (!TryParseCron(body.CronExpression, out var parsed))
                return BadRequest(new
                {
                    success = false,
                    error = new
                    {
                        code = "INVALID_CRON",
                        message = $"The cron expression '{body.CronExpression}' is not valid. " +
                                  "A cron expression has five fields: minute, hour, day-of-month, month, day-of-week. " +
                                  "Example: 0 */4 * * * (every 4 hours)."
                    }
                });

            row.CronExpression = body.CronExpression;
            row.NextRunAt      = parsed!.GetNextOccurrence(DateTime.UtcNow, TimeZoneInfo.Utc);
        }

        if (body.IsEnabled.HasValue)
            row.IsEnabled = body.IsEnabled.Value;

        await _db.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>Moves a task one place up or down in the priority order (admin).</summary>
    [HttpPost("{id}/priority")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> MovePriority(string id, [FromBody] MoveBackgroundTaskRequest body)
    {
        var direction = string.Equals(body.Direction, "up", StringComparison.OrdinalIgnoreCase) ? -1
            : string.Equals(body.Direction, "down", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (direction == 0)
            return BadRequest(new { success = false, error = new { code = "INVALID_DIRECTION", message = "Direction must be 'up' or 'down'." } });

        var moved = await _gate.MoveAsync(id, direction);
        return Ok(new { success = true, moved });
    }

    /// <summary>Triggers a task immediately. Returns 409 if already running.</summary>
    [HttpPost("{id}/run")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RunNow(string id)
    {
        // A person pressed Run: the work this starts carries that with it (see PluginCallContext).
        using var person = Chronicle.Plugins.PluginCallContext.BeginPersonStarted();
        var result = await _scheduler.TriggerNowAsync(id);

        return result switch
        {
            TriggerResult.Started        => Accepted(new { success = true, message = "Task started." }),
            TriggerResult.AlreadyRunning => Conflict(new
            {
                success = false,
                error = new
                {
                    code = "TASK_ALREADY_RUNNING",
                    message = "This task is already running. Wait for it to finish before running it again."
                }
            }),
            TriggerResult.NotFound => NotFound(new
            {
                success = false,
                error = new { code = "TASK_NOT_FOUND", message = $"No background task with ID '{id}' was found." }
            }),
            _ => StatusCode(500)
        };
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// True if <paramref name="namespacedTaskId"/> (the stored "{pluginId}:{taskId}" row id) has
    /// an actual handler -- same authority PluginTaskRunner.RunAsync itself uses, so this can't
    /// drift from what Run Now will really do. See IsRunnable's own comment for the bug this closes.
    /// </summary>
    private bool IsPluginTaskRunnable(string pluginId, string namespacedTaskId)
    {
        var bareTaskId = namespacedTaskId.Contains(':')
            ? namespacedTaskId[(namespacedTaskId.IndexOf(':') + 1)..]
            : namespacedTaskId;

        return PluginTaskRunner.WellKnownTaskIds.Contains(bareTaskId) ||
               _pluginRegistry.GetPluginTask(pluginId, bareTaskId) is not null;
    }

    private static bool TryParseCron(string expression, out CronExpression? parsed)
    {
        try
        {
            parsed = CronExpression.Parse(expression);
            return true;
        }
        catch
        {
            parsed = null;
            return false;
        }
    }
}

public record BackgroundTaskDto(
    string    TaskId,
    string    DisplayName,
    string    Description,
    string    CronExpression,
    bool      IsEnabled,
    bool      IsRunning,
    DateTime? LastRunAt,
    bool?     LastRunSucceeded,
    string?   LastErrorMessage,
    DateTime? NextRunAt,
    // Plugin branding — null for system tasks
    string?   PluginId,
    string?   PluginName,
    string?   PluginIconUrl,
    string?   BrandColorLight,
    string?   BrandColorDark,
    bool      Schedulable,
    bool      IsRunnable,
    BackgroundTaskRunConfirmationDto? RunConfirmation,
    // Set when the owning plugin's files changed without approval and it was not loaded: its tasks cannot run.
    DateTime? PluginIntegrityBlockedAt = null,
    // 1 is the highest priority; every task has its own. Of two tasks that conflict the higher one runs and the other waits.
    int       Priority = 0,
    // A heavy database writer: conflicts with every other task.
    bool      Exclusive = false,
    // Set while the task is paused or queued: the name of the higher-priority task it is waiting for.
    string?   WaitingFor = null
);

public record MoveBackgroundTaskRequest(string Direction);

public record BackgroundTaskRunConfirmationDto(string Title, string Message);

public record UpdateBackgroundTaskRequest(
    string? CronExpression,
    bool? IsEnabled
);
