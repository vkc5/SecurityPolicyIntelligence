using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Security;
using SecurityPolicy.Web.ViewModels;

namespace SecurityPolicy.Web.Controllers;

/// <summary>
/// The employee AI assistant. All data comes from the API, which enforces conversation ownership and document access;
/// answers are rendered as encoded plain text (never as HTML). Non-streaming by design: only answers that passed
/// server-side validation are ever shown.
/// </summary>
public sealed class AssistantController(PortalApiClient api) : Controller
{
    public async Task<IActionResult> Index(Guid? id, CancellationToken cancellationToken)
    {
        var availability = await api.GetAiAvailabilityAsync(cancellationToken);
        var conversations = await api.ListConversationsAsync(cancellationToken);
        if (!availability.Succeeded || !conversations.Succeeded)
        {
            return View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        ConversationResponse? current = null;
        if (id is { } conversationId)
        {
            var loaded = await api.GetConversationAsync(conversationId, cancellationToken);
            if (!loaded.Succeeded)
            {
                this.Error("That conversation was not found.");
                return RedirectToAction(nameof(Index), new { id = (Guid?)null });
            }

            current = loaded.Value;
        }

        return View(new AssistantPageViewModel(conversations.Value!, current, availability.Value!, new AskFormModel { ConversationId = id }));
    }

    [HttpPost]
    public async Task<IActionResult> Ask([Bind(Prefix = "Form")] AskFormModel form, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            this.Error(ModelState.Values.SelectMany(v => v.Errors).FirstOrDefault()?.ErrorMessage ?? "Enter a question.");
            return RedirectToAction(nameof(Index), new { id = form.ConversationId });
        }

        Guid conversationId;
        if (form.ConversationId is { } existing)
        {
            conversationId = existing;
        }
        else
        {
            var created = await api.CreateConversationAsync(cancellationToken);
            if (!created.Succeeded)
            {
                this.Error(created.Problem!.Title);
                return RedirectToAction(nameof(Index));
            }

            conversationId = created.Value!.Id;
        }

        var answer = await api.AskAsync(conversationId, form.Question, cancellationToken);
        if (!answer.Succeeded)
        {
            this.Error(answer.Problem!.Status == StatusCodes.Status429TooManyRequests
                ? "You have asked several questions in a short time. Wait a minute and try again."
                : answer.Problem.Title);
        }

        return Redirect(Url.Action(nameof(Index), new { id = conversationId }) + "#latest");
    }

    [HttpPost]
    public async Task<IActionResult> New(CancellationToken cancellationToken)
    {
        var created = await api.CreateConversationAsync(cancellationToken);
        if (!created.Succeeded)
        {
            this.Error(created.Problem!.Title);
            return RedirectToAction(nameof(Index));
        }

        return RedirectToAction(nameof(Index), new { id = created.Value!.Id });
    }

    [HttpPost]
    public async Task<IActionResult> Rename(Guid id, string? title, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            this.Error("Enter a title.");
            return RedirectToAction(nameof(Index), new { id });
        }

        var renamed = await api.RenameConversationAsync(id, title, cancellationToken);
        if (renamed.Succeeded)
        {
            this.Success("The conversation was renamed.");
        }
        else
        {
            this.Error(renamed.Problem!.Title);
        }

        return RedirectToAction(nameof(Index), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var deleted = await api.DeleteConversationAsync(id, cancellationToken);
        if (deleted.Succeeded)
        {
            this.Success("The conversation was deleted.");
        }
        else
        {
            this.Error(deleted.Problem!.Title);
        }

        return RedirectToAction(nameof(Index), new { id = (Guid?)null });
    }

    [HttpPost]
    public async Task<IActionResult> Feedback(Guid messageId, Guid conversationId, string feedback, CancellationToken cancellationToken)
    {
        var result = await api.SendFeedbackAsync(messageId, feedback, cancellationToken);
        if (result.Succeeded)
        {
            this.Success("Thank you for your feedback.");
        }
        else
        {
            this.Error(result.Problem!.Title);
        }

        return Redirect(Url.Action(nameof(Index), new { id = conversationId }) + "#m-" + messageId.ToString("N"));
    }

    /// <summary>Authorized preview of a cited source; 404 when it is not the caller's or no longer readable.</summary>
    public async Task<IActionResult> Source(Guid id, Guid? conversationId, CancellationToken cancellationToken)
    {
        var evidence = await api.GetEvidenceAsync(id, cancellationToken);
        return evidence.Succeeded ? View(new EvidencePageViewModel(evidence.Value!, conversationId)) : NotFound();
    }
}
