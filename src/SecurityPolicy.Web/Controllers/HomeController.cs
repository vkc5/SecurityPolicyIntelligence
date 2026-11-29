using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Models;
using SecurityPolicy.Web.ViewModels;

namespace SecurityPolicy.Web.Controllers;

[AllowAnonymous]
public sealed class HomeController(FoundationApiClient apiClient, IWebHostEnvironment environment) : Controller
{
    /// <summary>Signed-in users go to their dashboard; others see the sign-in landing with service status.</summary>
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToAction("Index", "Dashboard");
        }

        FoundationStatus status = await apiClient.GetStatusAsync(cancellationToken);
        return View(new HomeViewModel(environment.EnvironmentName, status.ApiAvailable, status.DatabaseReady));
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() =>
        View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Status(int code) => View("Status", code);
}
