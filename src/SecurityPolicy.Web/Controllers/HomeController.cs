using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Models;
using SecurityPolicy.Web.ViewModels;

namespace SecurityPolicy.Web.Controllers;

public sealed class HomeController(FoundationApiClient apiClient, IWebHostEnvironment environment) : Controller
{
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        FoundationStatus status = await apiClient.GetStatusAsync(cancellationToken);
        return View(new HomeViewModel(environment.EnvironmentName, status.ApiAvailable, status.DatabaseReady));
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() =>
        View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
}
