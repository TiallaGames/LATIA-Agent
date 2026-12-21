using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Cron;
using LLATIA.Agent.Tools;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    public async Task<object> InvokeWorkspaceSchedulerAsync(string method, JsonElement args, CancellationToken ct)
    {
        await EnsureWorkspaceReadyAsync(ct).ConfigureAwait(false);
        var store=_cronStore??throw new InvalidOperationException("The scheduler is unavailable.");
        var id=args.TryGetProperty("id",out var identifier)?identifier.GetString():null;
        if(method=="scheduled.list")return (await store.ListAsync(ct).ConfigureAwait(false)).Select(ProjectScheduledJob).ToArray();
        if(method=="scheduled.tools")return (_tools?.Names??[]).Where(name=>name!="cronjob").Select(name=>{
            var entry=_tools!.GetEntry(name)!;
            return new {id=name,name,description=entry.Description??entry.Toolset,enabled=true,risk=entry.Toolset};
        }).ToArray();
        if(method=="scheduled.history")
        {
            var job=await store.GetAsync(id!,ct).ConfigureAwait(false)??throw new ArgumentException("Unknown task.");
            var records=await _cronExecutions!.ListAsync(job.Id,50,cancellationToken:ct).ConfigureAwait(false);
            var sessions=await Sessions.ListSessionsAsync(ct).ConfigureAwait(false);
            return records.Select(record=>new {id=record.Id,taskId=job.Id,taskTitle=job.Name,firedAt=record.StartedAt??record.ClaimedAt,
                finishedAt=record.FinishedAt,durationMs=record.FinishedAt is {} end?(double?)(end-(record.StartedAt??record.ClaimedAt)).TotalMilliseconds:null,
                status=record.Status switch {CronExecutionStatus.Completed=>"success",CronExecutionStatus.Failed or CronExecutionStatus.Unknown=>"failed",_=>"running"},
                errorMessage=record.Error,effectiveToolIds=DesktopAllowedTools(job),
                sessionId=sessions.FirstOrDefault(session=>session.Id.StartsWith($"cron_{job.Id}_{(record.StartedAt??record.ClaimedAt).UtcDateTime:yyyyMMdd_HHmmss}_",StringComparison.Ordinal))?.Id}).ToArray();
        }
        if(string.IsNullOrWhiteSpace(id)&&method is not "scheduled.add")throw new ArgumentException("Task id is required.");
        if(method=="scheduled.delete")return await store.DeleteAsync(id!,ct).ConfigureAwait(false);
        if(method=="scheduled.fire") {await store.TriggerAsync(id!,ct).ConfigureAwait(false);return true;}
        if(method=="scheduled.toggle")return ProjectScheduledJob(await store.UpdateAsync(id!,new CronJobPatch {Enabled=args.GetProperty("enabled").GetBoolean()},ct).ConfigureAwait(false));
        if(method is not ("scheduled.add" or "scheduled.update"))throw new ArgumentException("Unknown scheduler operation.");
        var input=args.GetProperty("input");
        var title=input.GetProperty("title").GetString()?.Trim();var prompt=input.GetProperty("prompt").GetString()?.Trim();
        if(string.IsNullOrWhiteSpace(title)||title.Length>160||string.IsNullOrWhiteSpace(prompt)||prompt.Length>100000)throw new ArgumentException("A title and task prompt are required.");
        var workdir=input.GetProperty("workspaceBinding").GetProperty("workspaceRoot").GetString();
        if(string.IsNullOrWhiteSpace(workdir)||!Path.IsPathRooted(workdir)||!Directory.Exists(workdir))throw new ArgumentException("Choose an existing workspace directory.");
        var schedule=input.GetProperty("schedule");var expression=WorkspaceScheduleExpression(schedule);
        var mode=input.GetProperty("mode").GetString();if(mode is not ("work" or "code"))throw new ArgumentException("Scheduled tasks require Work or Code mode.");
        var allowed=input.GetProperty("allowedToolIds").EnumerateArray().Select(value=>value.GetString()??"").Distinct(StringComparer.Ordinal).ToArray();
        if(allowed.Length>512||allowed.Any(name=>name.Length>256||name.Any(char.IsControl)))throw new ArgumentException("Invalid task tool list.");
        var toolMode=input.GetProperty("toolMode").GetString();if(toolMode is not ("all-enabled" or "allow-list"))throw new ArgumentException("Invalid task tool mode.");
        var maxRuns=input.TryGetProperty("maxRuns",out var maximum)&&maximum.ValueKind==JsonValueKind.Number?maximum.GetInt32():(int?)null;
        DateTimeOffset? endAt=input.TryGetProperty("endAt",out var ending)&&ending.ValueKind==JsonValueKind.String?DateTimeOffset.Parse(ending.GetString()!,CultureInfo.InvariantCulture):null;
        if(maxRuns is <=0 || endAt<=DateTimeOffset.UtcNow)throw new ArgumentException("Choose a future end date or a positive run limit.");
        var desktop=new JsonObject { ["schedule"]=JsonNode.Parse(schedule.GetRawText()),["mode"]=mode,["toolMode"]=toolMode,["allowedToolIds"]=JsonSerializer.SerializeToNode(allowed) };
        var enabled=input.GetProperty("enabled").GetBoolean();
        CronJob saved;
        if(method=="scheduled.add")
        {
            var config=await LLATIA.Agent.Config.AgentConfigSnapshot.LoadAsync(Home,cancellationToken:ct).ConfigureAwait(false);
            saved=await store.CreateAsync(new CronJobCreateRequest {Name=title,Prompt=prompt!,Schedule=expression,Workdir=workdir,Enabled=enabled,
                EndAt=endAt,MaxRuns=maxRuns,Origin=new JsonObject {["workspace_ui"]=desktop},Model=ReadConfigurationString(config.Resolve("model.default")),Provider=ReadConfigurationString(config.Resolve("model.provider"))},ct).ConfigureAwait(false);
        }
        else
        {
            var current=await store.GetAsync(id!,ct).ConfigureAwait(false)??throw new ArgumentException("Unknown task.");
            if(current.State=="running")throw new InvalidOperationException("Wait for the running task to finish before editing it.");
            var origin=current.Origin?.DeepClone() as JsonObject??new JsonObject();origin["workspace_ui"]=desktop;
            saved=await store.UpdateAsync(id!,new CronJobPatch {Name=title,Prompt=prompt,Schedule=expression,Workdir=workdir,Enabled=enabled,
                EndAt=endAt,ClearEndAt=endAt is null,MaxRuns=maxRuns,ClearMaxRuns=maxRuns is null,Origin=origin},ct).ConfigureAwait(false);
        }
        return ProjectScheduledJob(saved);
    }

    private static string[] DesktopAllowedTools(CronJob job) => (job.Origin?["workspace_ui"]?["allowedToolIds"] as JsonArray??[]).Select(value=>value?.GetValue<string>()??"").ToArray();
    private static object ProjectScheduledJob(CronJob job)
    {
        var desktop=job.Origin?["workspace_ui"] as JsonObject;
        JsonNode schedule;
        if(desktop?["schedule"] is {} original)schedule=original.DeepClone();
        else if(job.Schedule.Kind=="once")schedule=new JsonObject {["kind"]="once",["runAt"]=job.Schedule.RunAt?.ToString("O")};
        else if(job.Schedule.Kind=="interval")schedule=new JsonObject {["kind"]="interval",["every"]=job.Schedule.Minutes,["unit"]="minutes"};
        else schedule=new JsonObject {["kind"]="cron",["expression"]=job.Schedule.Expr};
        return new {id=job.Id,title=job.Name,prompt=job.Prompt,enabled=job.Enabled,schedule,nextFireAt=job.NextRunAt,runCount=job.Repeat?.Completed??0,maxRuns=job.Repeat?.Times,
            endAt=job.EndAt,workspaceBinding=job.Workdir is {} root?new {workspaceRoot=root,displayName=Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)),boundAt=job.CreatedAt.ToUnixTimeMilliseconds()}:null,
            lastFiredAt=job.LastRunAt,toolMode=desktop?["toolMode"]?.GetValue<string>()??"all-enabled",allowedToolIds=DesktopAllowedTools(job),createdAt=job.CreatedAt,updatedAt=job.UpdatedAt,mode=desktop?["mode"]?.GetValue<string>()??"work"};
    }

    private static string WorkspaceScheduleExpression(JsonElement schedule)
    {
        var kind=schedule.GetProperty("kind").GetString();
        if(kind=="cron"){var raw=schedule.GetProperty("expression").GetString();if(string.IsNullOrWhiteSpace(raw))throw new ArgumentException("Cron expression is required.");return raw;}
        if(kind=="once"){var date=DateTimeOffset.Parse(schedule.GetProperty("runAt").GetString()!,CultureInfo.InvariantCulture);if(date<=DateTimeOffset.UtcNow)throw new ArgumentException("Choose a future run time.");return date.ToUniversalTime().ToString("O");}
        if(kind=="interval"){var every=schedule.GetProperty("every").GetInt32();var unit=schedule.GetProperty("unit").GetString();if(every<=0||unit is not ("hours" or "minutes")||every>(unit=="hours"?168:1440))throw new ArgumentException("Invalid task interval.");return $"every {every} {unit}";}
        if(!TimeOnly.TryParseExact(schedule.GetProperty("timeOfDay").GetString(),"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time))throw new ArgumentException("Time must use HH:mm.");
        var day=schedule.TryGetProperty("dayOfMonth",out var dayValue)?dayValue.GetInt32():1;var month=schedule.TryGetProperty("month",out var monthValue)?monthValue.GetInt32():1;
        var weekday=schedule.TryGetProperty("dayOfWeek",out var weekValue)?weekValue.GetInt32():1;
        if(day is <1 or >31||month is <1 or >12||weekday is <0 or >6)throw new ArgumentException("Invalid task calendar date.");
        return kind switch {"daily"=>$"{time.Minute} {time.Hour} * * *","weekdays"=>$"{time.Minute} {time.Hour} * * 1-5","weekly"=>$"{time.Minute} {time.Hour} * * {weekday}","monthly"=>$"{time.Minute} {time.Hour} {day} * *","yearly"=>$"{time.Minute} {time.Hour} {day} {month} *",_=>throw new ArgumentException("Unknown schedule.")};
    }
}
