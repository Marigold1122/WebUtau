using WebUtau.ServiceCore;
using System.Text.Json;
using DiffSingerApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace DiffSingerApi.Controllers;

[ApiController]
[Route("api/ai")]
public class LyricAIController : ControllerBase {
    private readonly LyricAIService _service;
    private readonly LyricAIRateLimiter _limiter;
    private readonly LyricAIOptions _options;

    private readonly ServiceRuntimeOptions runtime;
    private readonly RedisJobCoordinator? redis;

    public LyricAIController(
        LyricAIService service,
        LyricAIRateLimiter limiter,
        IOptions<LyricAIOptions> options, ServiceRuntimeOptions? runtime = null, RedisJobCoordinator? redis = null) {
        this.runtime = runtime ?? new();
        this.redis = redis;
        _service = service;
        _limiter = limiter;
        _options = options.Value;
    }

    public sealed class GenerateLyricRequest {
        public List<MessageDto> Messages { get; set; } = new();
        // 透传给 LyricAIService——服务里走"自校验 + 错位反馈重试"时要按 syllableCount
        // 比对 LLM 输出，并在重试时把具体错位写进纠错提示
        public JsonElement? MusicStructure { get; set; }
        // 注意：本接口"故意"不接收用户自带 API key——
        // 用户填了自己 key 时，前端会绕过本后端、浏览器直连 LLM 厂商。
        // 这里彻底不暴露相关字段，从源头杜绝任何"无意泄露"路径
    }

    public sealed class MessageDto {
        public string Role { get; set; } = "";
        public string Content { get; set; } = "";
    }

    public sealed class QuotaDto {
        public int Used { get; set; }
        public int Remaining { get; set; }
        public int Limit { get; set; }
    }

    // parseFailure：服务端"自校验 + 重试"用尽后仍不合规时的结构化原因——
    // 字段名跟前端 parseLyricResponse 输出对齐，前端 _formatAIError 直接复用 i18n key
    public sealed class ParseFailureDto {
        public string Reason { get; set; } = "";
        public int? PhraseIndex { get; set; }
        public int? Expected { get; set; }
        public int? Actual { get; set; }
    }

    public sealed class GenerateLyricResponse {
        public string? Content { get; set; }
        public QuotaDto? Quota { get; set; }
        public string? Message { get; set; }
        public ParseFailureDto? ParseFailure { get; set; }
    }

    [HttpPost("lyric")]
    public async Task<IActionResult> Lyric([FromBody] GenerateLyricRequest req, CancellationToken ct) {
        if (runtime.EnableLyricAI != true) return StatusCode(403);
        if (req == null || req.Messages == null || req.Messages.Count == 0) {
            return BadRequest(new GenerateLyricResponse { Message = "messages 不能为空" });
        }

        // 这一路只走平台 key + 按 IP 限速。用户自带 key 的请求由前端直连 LLM 厂商，
        // 根本不会到这里——所以不需要也不能区分"是否用户 key"
        if (req.Messages.Any(m => m == null) || req.Messages.Sum(m => (long)(m.Content?.Length ?? 0) + (m.Role?.Length ?? 0)) > runtime.LyricAIMaxPromptChars)
            return BadRequest(new GenerateLyricResponse { Message = "提示词过长" });
        var ip = Gateway.ClientIp(HttpContext);
        var day = RedisJobCoordinator.Day;
        var limit = _options.DailyLimitPerIp;
        var (allowed, snap) = runtime.Internet
            ? Snapshot(await redis!.ConsumeIpAsync(ip, day, limit))
            : _limiter.TryConsume(ip, limit);
        async Task<LyricAIRateLimiter.QuotaSnapshot> RefundAsync() => runtime.Internet
            ? Snapshot(await redis!.RefundIpAsync(ip, day)).Item2
            : _limiter.Refund(ip, limit);
        if (!allowed) {
            var quotaDto = ToDto(snap);
            return StatusCode(429, new GenerateLyricResponse {
                Quota = quotaDto,
                Message = $"今日额度已用完（{snap.Used}/{snap.Limit}），可填写自己的 API key 不限次数",
            });
        }

        var serviceReq = new LyricAIService.GenerateRequest(
            Messages: req.Messages.Select(m => new LyricAIService.ChatMessage(m.Role ?? "user", m.Content ?? "")).ToList(),
            MusicStructure: req.MusicStructure);

        // 服务内部会做最多 3 次"自校验 + 错位反馈重试"——错位句 ≤ 5 时走**局部修订**
        // 模式（只让 LLM 重写错位的几句、后端把它合并回上一轮的对句），其他场景走完整
        // 重投。**所有内部重试都在这一个 HTTP 请求里完成、共用同一次配额扣减**——
        // 用户拿到一份完整歌词必然只消耗一次每日免费配额。
        // 返回时只剩两种：成功，或重试用尽仍不合规
        var result = await _service.GenerateAsync(serviceReq, ct);

        // 上游错误（401 / 超时 / 网络）——retries 之后没拿到合规歌词，退还配额
        if (!result.Ok && result.ParseFailure == null) {
            var refunded = await RefundAsync();
            int status = result.UpstreamStatus is 401 or 429 or 400 ? result.UpstreamStatus.Value : 500;
            return StatusCode(status, new GenerateLyricResponse {
                Quota = ToDto(refunded),
                Message = result.ErrorMessage,
            });
        }

        // 重试用尽仍不合规——退还配额，告诉前端结构化的失败原因（用最后一次的错位）
        if (!result.Ok && result.ParseFailure != null) {
            var refunded = await RefundAsync();
            return StatusCode(422, new GenerateLyricResponse {
                Quota = ToDto(refunded),
                ParseFailure = ToDto(result.ParseFailure),
                Content = result.Content, // 保留原始内容方便排查；前端会忽略它走 ParseFailure 路径
                Message = result.ErrorMessage ?? "AI 多次尝试都未能匹配音节数，建议换主题或换 Pro 模型重试",
            });
        }

        return Ok(new GenerateLyricResponse {
            Content = result.Content,
            Quota = ToDto(snap),
        });
    }

    [HttpGet("lyric/quota")]
    public async Task<IActionResult> Quota() {
        if (runtime.EnableLyricAI != true) return StatusCode(403);
        var ip = Gateway.ClientIp(HttpContext);
        var snap = runtime.Internet ? Snapshot(await redis!.PeekIpAsync(ip, RedisJobCoordinator.Day)).Item2
            : _limiter.Peek(ip, _options.DailyLimitPerIp);
        return Ok(ToDto(snap));
    }

    private static QuotaDto ToDto(LyricAIRateLimiter.QuotaSnapshot snap)
        => new QuotaDto { Used = snap.Used, Remaining = snap.Remaining, Limit = snap.Limit };

    private static ParseFailureDto ToDto(LyricAIService.LyricParseFailure failure)
        => new ParseFailureDto {
            Reason = failure.Reason,
            PhraseIndex = failure.PhraseIndex,
            Expected = failure.Expected,
            Actual = failure.Actual,
        };

    private (bool, LyricAIRateLimiter.QuotaSnapshot) Snapshot(int used) {
        var limit = Math.Max(0, _options.DailyLimitPerIp);
        var count = used < 0 ? limit : used;
        return (used >= 0, new(count, Math.Max(0, limit - count), limit));
    }
}
