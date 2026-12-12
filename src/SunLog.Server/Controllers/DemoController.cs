using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Demo;

namespace SunLog.Server.Controllers;

[Route("api/demo")]
public sealed class DemoController(
    ISunLogMetadataStore meta,
    SunLogIngestionPipeline pipeline) : SunLogControllerBase
{
    [HttpPost("simulate")]
    public async Task<IActionResult> SimulateTraffic([FromQuery] string? projectId, [FromQuery] int? count, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();

        var pid = projectId;
        if (string.IsNullOrWhiteSpace(pid))
        {
            var projects = await meta.GetProjectsAsync(ct);
            var accessible = IsAdmin
                ? projects
                : projects.Where(p => CanAccessProject(p.Id)).ToList();
            pid = accessible.FirstOrDefault()?.Id;
            if (string.IsNullOrWhiteSpace(pid))
                return ForbiddenJson("当前账号尚未分配任何可访问项目，无法注入仿真数据");
        }
        else if (!CanAccessProject(pid))
        {
            return ForbiddenJson();
        }

        var batch = DemoTrafficSimulator.GenerateBatch(pid, Math.Clamp(count ?? 36, 5, 200));
        var accepted = pipeline.EnqueueBatch(batch);
        await pipeline.FlushNowAsync(ct);

        return Ok(new { simulated = accepted, projectId = pid });
    }
}
