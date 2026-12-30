using Sphene.API.SignalR;
using SpheneServer.Hubs;
using SpheneServer.Services;
using SpheneShared.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace SpheneServer.Controllers;

[Route("/msgc")]
[Authorize(Policy = "Internal")]
public class ClientMessageController : Controller
{
    private readonly ILogger<ClientMessageController> _logger;
    private readonly IHubContext<SpheneHub, ISpheneHub> _hubContext;
    private readonly SupporterStatusPushService _supporterStatusPushService;

    public ClientMessageController(ILogger<ClientMessageController> logger, IHubContext<SpheneHub, ISpheneHub> hubContext,
        SupporterStatusPushService supporterStatusPushService)
    {
        _logger = logger;
        _hubContext = hubContext;
        _supporterStatusPushService = supporterStatusPushService;
    }

    [Route("sendMessage")]
    [HttpPost]
    public async Task<IActionResult> SendMessage([FromBody] ClientMessage msg)
    {
        bool hasUid = !string.IsNullOrEmpty(msg?.UID);

        if (!hasUid)
        {
            _logger.LogInformation("Sending Message of severity {severity} to all online users: {message}", msg.Severity, msg.Message);
            await _hubContext.Clients.All.Client_ReceiveServerMessage(msg.Severity, msg.Message).ConfigureAwait(false);
        }
        else
        {
            _logger.LogInformation("Sending Message of severity {severity} to user {uid}: {message}", msg.Severity, msg.UID, msg.Message);
            await _hubContext.Clients.User(msg.UID).Client_ReceiveServerMessage(msg.Severity, msg.Message).ConfigureAwait(false);
        }

        return Empty;
    }

    [Route("supporterStatus")]
    [HttpPost]
    public async Task<IActionResult> UpdateSupporterStatus([FromBody] ClientSupporterStatusUpdate msg)
    {
        if (string.IsNullOrWhiteSpace(msg?.UID)) return BadRequest();

        _logger.LogInformation("Pushing supporter status to user {uid}", msg.UID);
        var pushed = await _supporterStatusPushService.PushAsync(msg.UID, HttpContext.RequestAborted).ConfigureAwait(false);
        return pushed ? Empty : NotFound();
    }
}
