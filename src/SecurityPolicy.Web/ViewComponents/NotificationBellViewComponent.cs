using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Contracts.Notifications;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.Web.ViewComponents;

/// <summary>Top-bar notification link with the unread count. A failed lookup never breaks the page.</summary>
public sealed class NotificationBellViewComponent(PortalApiClient api, ILogger<NotificationBellViewComponent> logger) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        int? unread = null;
        if (User.Identity?.IsAuthenticated == true)
        {
            try
            {
                ApiResult<UnreadCountResponse> result = await api.GetUnreadNotificationCountAsync(HttpContext.RequestAborted);
                unread = result.Succeeded ? result.Value!.UnreadCount : null;
            }
            catch (ApiUnavailableException)
            {
                logger.LogDebug("Unread notification count unavailable.");
            }
        }

        return View(unread);
    }
}
