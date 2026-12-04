using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Email;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Application.Users;

namespace SecurityPolicy.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AppLinks>();
        services.AddSingleton<EmailTemplates>();
        services.AddScoped<IAuditService, AuditService>();
        services.AddScoped<ISessionService, SessionService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IAccountService, AccountService>();
        services.AddScoped<IUserManagementService, UserManagementService>();
        services.AddScoped<IAdministratorBootstrapper, AdministratorBootstrapper>();
        services.AddScoped<IAccessSubjectResolver, AccessSubjectResolver>();
        services.AddScoped<ICategoryService, CategoryService>();
        services.AddScoped<IDocumentService, DocumentService>();
        services.AddScoped<IDocumentDeletionService, DocumentDeletionService>();
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddScoped<IProcessingService, ProcessingService>();
        services.AddScoped<IDocumentProcessor, DocumentProcessor>();

        // Phase 4: indexing, hybrid retrieval, grounded answers.
        services.AddScoped<Indexing.IEmbeddingIndexer, Indexing.EmbeddingIndexer>();
        services.AddScoped<Indexing.IIndexingService, Indexing.IndexingService>();
        services.AddScoped<Retrieval.IRetrievalScopeResolver, Retrieval.RetrievalScopeResolver>();
        services.AddScoped<Retrieval.IRetrievalService, Retrieval.RetrievalService>();
        services.AddScoped<Assistant.IAssistantService, Assistant.AssistantService>();
        services.AddScoped<Assistant.IQueryUnderstandingService, Assistant.QueryUnderstandingService>();
        services.AddScoped<Ai.IAiStatusService, Ai.AiStatusService>();
        services.AddSingleton<Assistant.GenerationGate>();
        return services;
    }
}
