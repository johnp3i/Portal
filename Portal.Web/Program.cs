using System.Collections.ObjectModel;
using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Identity;
using Portal.Infrastructure.Interceptors;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Repositories.Import;
using Portal.Infrastructure.Repositories.Insight;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services;
using Portal.Infrastructure.Services.Import;
using Portal.Infrastructure.Services.Sales;
using Portal.Web.Extensions;
using Portal.Web.Security;
using Portal.Web.Services;
using Serilog;
using Serilog.Sinks.MSSqlServer;
using Portal.Web.BackgroundServices;
using Portal.Web.Middleware;
using Portal.Web.Services.Billing;
using Portal.Web.Services.Stripe;

var builder = WebApplication.CreateBuilder(args);

// --- Audit Interceptor (scoped to match PortalDbContext lifetime) ---
// AuditInterceptor writes audit records via its own DbContext instance to avoid
// a circular dependency: PortalDbContext → AuditInterceptor → AuditLogRepository → PortalDbContext.
// The interceptor's AuditLogRepository uses a plain DbContext (no interceptors attached).
builder.Services.AddScoped<AuditInterceptor>(sp =>
{
    var tenantService = sp.GetRequiredService<ICurrentTenantService>();
    var httpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();

    // Build a plain PortalDbContext (no interceptors) for the audit write path
    var connectionString = builder.Configuration.GetConnectionString("PortalDb");
    var auditOptions = new DbContextOptionsBuilder<PortalDbContext>()
        .UseSqlServer(connectionString)
        .Options;
    var auditDbContext = new PortalDbContext(auditOptions, tenantService);
    var auditLogRepository = new AuditLogRepository(auditDbContext);

    return new AuditInterceptor(tenantService, httpContextAccessor, auditLogRepository);
});

// --- Database Contexts ---
builder.Services.AddDbContext<PortalDbContext>((sp, options) =>
{
    options.UseSqlServer(builder.Configuration.GetConnectionString("PortalDb"));
    options.AddInterceptors(sp.GetRequiredService<AuditInterceptor>());
});

builder.Services.AddDbContext<MembershipDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("MembershipDb")));

// --- ASP.NET Core Identity ---
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    // Password policy
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 8;
    options.Password.RequireNonAlphanumeric = true;
    options.Password.RequireUppercase = true;

    // Lockout policy
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
.AddEntityFrameworkStores<MembershipDbContext>()
.AddDefaultTokenProviders()
.AddClaimsPrincipalFactory<BusinessClaimsPrincipalFactory>();

// --- Cookie Authentication ---
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;

    // When the session has expired, the default behaviour is a 302 to /Account/Login — which for an
    // AJAX/fetch call returns the login HTML and makes JSON parsing fail with a generic error. For
    // AJAX/JSON requests, return a clean 401 with a small JSON body so the client-side interceptor
    // (see /js/session-expiry.js) can show a friendly prompt and redirect. Normal browser
    // navigations keep the standard redirect to the login page.
    options.Events.OnRedirectToLogin = context =>
    {
        if (IsAjaxish(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("{\"sessionExpired\":true}");
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };

    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (IsAjaxish(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("{\"accessDenied\":true}");
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});

// Shared AJAX/JSON request detection (mirrors the isAjax checks used across the permission filters).
static bool IsAjaxish(HttpRequest request)
    => request.Headers["X-Requested-With"] == "XMLHttpRequest"
       || request.ContentType?.Contains("application/json") == true
       || request.Headers["Accept"].ToString().Contains("application/json");

// --- Demo Session Cookie (isolated from primary authentication) ---
builder.Services.AddAuthentication().AddCookie("DemoScheme", options =>
{
    options.ExpireTimeSpan = TimeSpan.FromHours(2);
    options.SlidingExpiration = true;
    options.Cookie.Name = ".Portal.Demo";
    options.Events = new Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationEvents
    {
        OnRedirectToLogin = context =>
        {
            // Detect expired demo sessions and redirect to session-expired page
            if (context.Request.Cookies.ContainsKey(".Portal.Demo"))
            {
                context.Response.Redirect("/Demo/SessionExpired");
            }
            else
            {
                context.Response.Redirect(context.RedirectUri);
            }
            return Task.CompletedTask;
        }
    };
});

// --- Application Services ---
builder.Services.AddHttpContextAccessor();
builder.Services.ConfigureWebsiteSettings(builder.Configuration);
builder.Services.ConfigureInvoiceSettings(builder.Configuration);
builder.Services.ConfigureEmailAccounts(builder.Configuration);
builder.Services.ConfigureEmail();

// --- Stripe ---
builder.Services.ConfigureStripe(builder.Configuration);
builder.Services.AddScoped<ICheckoutService, CheckoutService>();
builder.Services.AddScoped<IWebhookProcessingService, WebhookProcessingService>();
builder.Services.AddScoped<IProvisioningService, ProvisioningService>();
builder.Services.AddScoped<ISetupWizardService, SetupWizardService>();
builder.Services.AddScoped<ISubscriptionPlanService, SubscriptionPlanService>();
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddScoped<IInvoiceSequenceRepository>(sp =>
    new InvoiceSequenceRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IInvoiceNumberGenerator, InvoiceNumberGenerator>();
builder.Services.AddScoped<IVatCalculationService, VatCalculationService>();
builder.Services.AddScoped<IInvoiceEmailService, InvoiceEmailService>();
builder.Services.AddScoped<IInvoiceBackfillService, InvoiceBackfillService>();
builder.Services.AddScoped<SubscriptionRepository>(sp =>
    new SubscriptionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<BillingInvoiceRepository>(sp =>
    new BillingInvoiceRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<BillingPaymentRepository>(sp =>
    new BillingPaymentRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<StripeCustomerRepository>(sp =>
    new StripeCustomerRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<WebhookEventRepository>(sp =>
    new WebhookEventRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<BusinessRepository>(sp =>
    new BusinessRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<CustomerRepository>(sp =>
    new CustomerRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<QuotationRepository>(sp =>
    new QuotationRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<QuotationLineRepository>(sp =>
    new QuotationLineRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<AuditLogRepository>(sp =>
    new AuditLogRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ProposalShareRepository>(sp =>
    new ProposalShareRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<BusinessLogoRepository>(sp =>
    new BusinessLogoRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ProposalSectionRepository>(sp =>
    new ProposalSectionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<QuotationContactRepository>(sp =>
    new QuotationContactRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LineItemCatalogRepository>(sp =>
    new LineItemCatalogRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<InvoiceRepository>(sp =>
    new InvoiceRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<InvoiceLineRepository>(sp =>
    new InvoiceLineRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<InvoiceSectionRepository>(sp =>
    new InvoiceSectionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<BusinessPaymentDetailRepository>(sp =>
    new BusinessPaymentDetailRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<SupplierRepository>(sp =>
    new SupplierRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IBusinessPlanRepository>(sp =>
    new BusinessPlanRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPlanRepository>(sp =>
    new PlanRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPlanFeatureRepository>(sp =>
    new PlanFeatureRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PlatformConfigRepository>(sp =>
    new PlatformConfigRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PromoCodeRepository>(sp =>
    new PromoCodeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PromoCodeRedemptionRepository>(sp =>
    new PromoCodeRedemptionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPlatformConfigService, PlatformConfigService>();
builder.Services.AddScoped<IPromoCodeService, PromoCodeService>();
builder.Services.AddScoped<IPromoEmailService, PromoEmailService>();
builder.Services.AddScoped<IPromoCodeValidationService, PromoCodeValidationService>();
builder.Services.AddScoped<ICurrentTenantService, CurrentTenantService>();
builder.Services.AddScoped<IRegistrationService, RegistrationService>();
builder.Services.AddScoped<IPlanService, PlanService>();
builder.Services.AddScoped<IIdentityEmailService, IdentityEmailService>();
builder.Services.AddScoped<IBusinessService, BusinessService>();
builder.Services.AddScoped<ICustomerService, CustomerService>();
builder.Services.AddScoped<IQuotationService, QuotationService>();
builder.Services.AddScoped<IInvitationService, InvitationService>();
builder.Services.AddScoped<IEmailService, PortalEmailService>();
builder.Services.AddScoped<IPermissionService, PermissionService>();
builder.Services.AddScoped<IPlanCheckService, PlanCheckService>();
builder.Services.AddScoped<ILogoService, LogoService>();
builder.Services.AddScoped<IViewRenderService, ViewRenderService>();
builder.Services.AddScoped<IProposalRenderer, ProposalRenderer>();
builder.Services.AddScoped<IProposalService, ProposalService>();
builder.Services.AddScoped<ILineItemCatalogService, LineItemCatalogService>();
builder.Services.AddScoped<IProposalSectionService, ProposalSectionService>();
builder.Services.AddScoped<IInvoiceService, InvoiceService>();
builder.Services.AddScoped<IInvoiceSectionService, InvoiceSectionService>();
builder.Services.AddScoped<InvoiceShareRepository>(sp =>
    new InvoiceShareRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IInvoiceRenderer, InvoiceRenderer>();
builder.Services.AddScoped<IInvoicePdfService, InvoicePdfService>();
builder.Services.AddScoped<IInvoiceExcelService, InvoiceExcelService>();
builder.Services.AddScoped<IProposalPdfService, ProposalPdfService>();
builder.Services.AddScoped<IInvoiceSharingService, InvoiceSharingService>();
builder.Services.AddScoped<InvoiceAcceptanceRepository>(sp =>
    new InvoiceAcceptanceRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IInvoiceAcceptanceService, InvoiceAcceptanceService>();
builder.Services.AddScoped<ProposalAcceptanceRepository>(sp =>
    new ProposalAcceptanceRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IProposalAcceptanceService, ProposalAcceptanceService>();
builder.Services.AddScoped<IDocumentDuplicationService, DocumentDuplicationService>();
builder.Services.AddScoped<IDocumentSoftDeleteService, DocumentSoftDeleteService>();
builder.Services.AddScoped<ISupplierService, SupplierService>();
builder.Services.AddScoped<ISupplierDashboardService, SupplierDashboardService>();
builder.Services.AddScoped<ExpenseCategoryRepository>(sp =>
    new ExpenseCategoryRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ExpenseCategoryLimitRepository>(sp =>
    new ExpenseCategoryLimitRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PurchaseRepository>(sp =>
    new PurchaseRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPurchaseService, PurchaseService>();
builder.Services.AddScoped<IExpenseCategoryService, ExpenseCategoryService>();
builder.Services.AddScoped<IExpenseCategoryLimitService, ExpenseCategoryLimitService>();
builder.Services.AddScoped<SupplierRecurringRuleRepository>(sp =>
    new SupplierRecurringRuleRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IRecurringExpenseValidationService, RecurringExpenseValidationService>();
builder.Services.AddScoped<ICsvImportService, CsvImportService>();

// Document Attachments
builder.Services.AddScoped<DocumentAttachmentRepository>(sp =>
    new DocumentAttachmentRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IFileStorageService, LocalFileStorageService>();
builder.Services.AddScoped<IDocumentAttachmentService, DocumentAttachmentService>();

// Purchase Import
builder.Services.AddScoped<ParserTemplateRepository>(sp =>
    new ParserTemplateRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ImportSessionRepository>(sp =>
    new ImportSessionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<SupplierImportProfileRepository>(sp =>
    new SupplierImportProfileRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IFileParsingService, FileParsingService>();
builder.Services.AddScoped<IImportValidationService, ImportValidationService>();
builder.Services.AddScoped<IDuplicateDetectionService, DuplicateDetectionService>();
builder.Services.AddScoped<IParserTemplateService, ParserTemplateService>();
builder.Services.AddScoped<IImportEngineService, ImportEngineService>();
builder.Services.AddScoped<VatSubmissionPeriodRepository>(sp =>
    new VatSubmissionPeriodRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<VatSubmissionRepository>(sp =>
    new VatSubmissionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IVatPeriodGenerationService, VatPeriodGenerationService>();
builder.Services.AddScoped<IVatSubmissionService, VatSubmissionService>();

// --- Revenue Ingestion (Z-Reports) ---
builder.Services.AddScoped<RevenueSourceRepository>(sp =>
    new RevenueSourceRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<RevenueSummaryRepository>(sp =>
    new RevenueSummaryRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IRevenueSourceService, RevenueSourceService>();
builder.Services.AddScoped<IRevenueSummaryService, RevenueSummaryService>();
builder.Services.AddScoped<IZReportImportService, ZReportImportService>();
builder.Services.AddScoped<ExternalSalesRecordRepository>(sp =>
    new ExternalSalesRecordRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ISalesImportService, SalesImportService>();

// --- External Platform Sales Import ---
builder.Services.AddScoped<ExternalPlatformRepository>(sp =>
    new ExternalPlatformRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IExternalPlatformService, ExternalPlatformService>();
builder.Services.AddScoped<IImportTemplateService, ImportTemplateService>();

// --- Platform Sales review page (read-only queries over the external sales records) ---
builder.Services.AddScoped<PlatformSalesRepository>(sp =>
    new PlatformSalesRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPlatformSalesService, PlatformSalesService>();

// --- Sales Pipeline ---
builder.Services.AddScoped<SalesContactRepository>(sp =>
    new SalesContactRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<SalesProductRepository>(sp =>
    new SalesProductRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadRequestRepository>(sp =>
    new LeadRequestRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadResponseRepository>(sp =>
    new LeadResponseRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadResponseTemplateRepository>(sp =>
    new LeadResponseTemplateRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<MeetingRepository>(sp =>
    new MeetingRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<MeetingProductRequestRepository>(sp =>
    new MeetingProductRequestRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<MeetingTeamMemberRepository>(sp =>
    new MeetingTeamMemberRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<MeetingOpportunityRepository>(sp =>
    new MeetingOpportunityRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadSourceTypeRepository>(sp =>
    new LeadSourceTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadSourceReferenceTypeRepository>(sp =>
    new LeadSourceReferenceTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadStatusTypeRepository>(sp =>
    new LeadStatusTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadPriorityTypeRepository>(sp =>
    new LeadPriorityTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadResponseTypeRepository>(sp =>
    new LeadResponseTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<MeetingTypeRepository>(sp =>
    new MeetingTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<FollowUpTaskTypeRepository>(sp =>
    new FollowUpTaskTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<LeadTrackingHistoryRepository>(sp =>
    new LeadTrackingHistoryRepository(sp.GetRequiredService<PortalDbContext>()));
// --- Prospects & Campaigns (complementary sub-area under Opportunities) ---
builder.Services.AddScoped<ProspectCampaignRepository>(sp =>
    new ProspectCampaignRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ProspectRepository>(sp =>
    new ProspectRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ProspectActivityRepository>(sp =>
    new ProspectActivityRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ActivityTypeRepository>(sp =>
    new ActivityTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ActivitySelfEvaluationRepository>(sp =>
    new ActivitySelfEvaluationRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<UserPracticeFocusRepository>(sp =>
    new UserPracticeFocusRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<Portal.Infrastructure.Services.Sales.IContactService, Portal.Infrastructure.Services.Sales.ContactService>();
builder.Services.AddScoped<ISalesProductService, SalesProductService>();
builder.Services.AddScoped<ILeadRequestService, LeadRequestService>();
builder.Services.AddScoped<IProspectCampaignService, ProspectCampaignService>();
builder.Services.AddScoped<IProspectService, ProspectService>();
builder.Services.AddScoped<IProspectActivityLogService, ProspectActivityLogService>();
builder.Services.AddScoped<IActivityTypeLookupService, ActivityTypeLookupService>();
builder.Services.AddScoped<IProspectSelfEvaluationService, ProspectSelfEvaluationService>();
builder.Services.AddScoped<IProspectImportService, ProspectImportService>();
builder.Services.AddScoped<IResponseService, ResponseService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.IBusinessTimeZoneService, Portal.Infrastructure.Services.BusinessTimeZoneService>();
builder.Services.AddScoped<IMeetingService, MeetingService>();
builder.Services.AddScoped<ITeamMemberService, TeamMemberService>();
builder.Services.AddScoped<IActivityFeedService, ActivityFeedService>();
builder.Services.AddScoped<IFollowUpTaskService, FollowUpTaskService>();
builder.Services.AddScoped<IInsightsService, InsightsService>();
builder.Services.AddScoped<ITimelineService, TimelineService>();
builder.Services.AddScoped<TeamMemberRepository>(sp =>
    new TeamMemberRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ActivityFeedRepository>(sp =>
    new ActivityFeedRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<FollowUpTaskRepository>(sp =>
    new FollowUpTaskRepository(sp.GetRequiredService<PortalDbContext>()));

// --- What's New Announcements ---
builder.Services.AddScoped<AnnouncementRepository>(sp =>
    new AnnouncementRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IAnnouncementService, AnnouncementService>();

// P&L services
builder.Services.AddScoped<IPnlService, PnlService>();
builder.Services.AddScoped<IPnlPdfService, PnlPdfService>();

// Expense Insights
builder.Services.AddScoped<IExpenseInsightsService, ExpenseInsightsService>();

// Payment Reminders
builder.Services.AddScoped<IPaymentReminderScheduleService, PaymentReminderScheduleService>();
builder.Services.AddScoped<IPaymentReminderService, PaymentReminderService>();
builder.Services.AddHostedService<PaymentReminderBackgroundService>();
// Phase 4b: nightly orphaned-file scan (report-only; no-op unless enabled in config).
builder.Services.AddHostedService<Portal.Web.BackgroundServices.OrphanedFileCleanupBackgroundService>();
builder.Services.AddScoped<IPaymentInstructionsService, PaymentInstructionsService>();

// --- Digital Assistants (Notification Spine) ---
builder.Services.Configure<Portal.Infrastructure.Services.Notifications.NotificationOptions>(
    builder.Configuration.GetSection(Portal.Infrastructure.Services.Notifications.NotificationOptions.SectionName));
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Portal.Infrastructure.Services.Notifications.NotificationOptions>>().Value);

// --- Cold Email Outreach ---
builder.Services.Configure<Portal.Infrastructure.Services.Outreach.OutreachOptions>(
    builder.Configuration.GetSection(Portal.Infrastructure.Services.Outreach.OutreachOptions.SectionName));
// Live Outreach_Settings (R36): OutreachOptions is scoped and comes from the provider, which merges
// the valid "Outreach." keys of [dbo].[PlatformConfig] over the configuration (cached 60 seconds).
// A dispatcher scope gets its cycle's snapshot through OutreachOptionsSnapshot.
builder.Services.AddSingleton<Portal.Web.Services.Outreach.OutreachSettingsProvider>();
builder.Services.AddSingleton<Portal.Infrastructure.Services.Outreach.IOutreachSettingsCache>(sp =>
    sp.GetRequiredService<Portal.Web.Services.Outreach.OutreachSettingsProvider>());
builder.Services.AddScoped<Portal.Web.Services.Outreach.OutreachOptionsSnapshot>();
builder.Services.AddScoped(sp =>
    sp.GetRequiredService<Portal.Web.Services.Outreach.OutreachOptionsSnapshot>().Options
    ?? sp.GetRequiredService<Portal.Web.Services.Outreach.OutreachSettingsProvider>().Current);

// Outreach repositories (raw SQL, explicit businessId, no tenant filter; one PortalDbContext per scope).
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.BusinessEnhancedModuleRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.CompliancePolicyRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.OutreachProfileRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.AuditEntryRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.SenderAccountRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.ReadinessItemRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.CampaignLimitRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.CampaignTestMailboxRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.OutreachQuotaRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.OutreachMessageRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.EmailLogRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.SuppressionListRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.DeliveryProblemRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.ColdOutreachReportRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.SuppressionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.ProspectEligibilityRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.OutcomeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.SendAttemptRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.DeliveryFailureRuleRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.ProspectAttributionRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.CampaignNoteRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.EvaluationGroupRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.OutreachReportRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.OutreachMarketRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.ProspectAnonymisationRepository(sp.GetRequiredService<PortalDbContext>()));

// Outreach services. The platform's own transactional mail identity is passed in so a sender
// account can never reuse it (R2.8, R2.9); only the host and usernames, never passwords.
builder.Services.AddSingleton(sp =>
{
    var website = sp.GetRequiredService<Portal.Web.Models.WebsiteSettings>();
    var accounts = sp.GetRequiredService<List<Portal.Web.Services.Email.EmailAccount>>();
    return new Portal.Infrastructure.Services.Outreach.PlatformMailIdentity
    {
        SmtpHost = website.EmailServer?.SmtpAddress,
        AccountUsernames = accounts
            .SelectMany(a => new[] { a.Username, a.SenderEmail })
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()
    };
});
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachTransaction>();
builder.Services.AddSingleton<Portal.Infrastructure.Services.Outreach.ISenderPasswordProtector, Portal.Infrastructure.Services.Outreach.SenderPasswordProtector>();
builder.Services.AddSingleton<Portal.Infrastructure.Services.Outreach.ISmtpConnectionTester, Portal.Web.Services.Outreach.MailKitSmtpConnectionTester>();
builder.Services.AddSingleton<Portal.Infrastructure.Services.Outreach.IReplyMailboxPasswordProtector, Portal.Infrastructure.Services.Outreach.ReplyMailboxPasswordProtector>();
builder.Services.AddSingleton<Portal.Infrastructure.Services.Outreach.IImapConnectionTester, Portal.Web.Services.Outreach.MailKitImapConnectionTester>();
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.ReplyMailboxRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.ReplyMailboxService>();
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.InboundMessageRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddSingleton<Portal.Infrastructure.Services.Outreach.IInboxClient, Portal.Web.Services.Outreach.MailKitInboxClient>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.InboxReaderService>();
builder.Services.AddScoped(sp => new Portal.Infrastructure.Repositories.Outreach.OutcomeReviewerRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutcomeReviewService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutcomeReviewNotifier>();
// Off unless OutreachOptions:EnableInboxReader is true; reads approved reply mailboxes read-only.
builder.Services.AddHostedService<Portal.Web.BackgroundServices.OutreachInboxReaderBackgroundService>();
builder.Services.AddSingleton<Portal.Web.Services.Outreach.IOutreachMailSender, Portal.Web.Services.Outreach.OutreachMailSender>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.IOutreachAdminAlert, Portal.Web.Services.Outreach.OutreachAdminAlertService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.IOutreachGateService, Portal.Infrastructure.Services.Outreach.OutreachGateService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.SenderAccountService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachAdminService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachProfileService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.CompliancePolicyService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.ReadinessService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.SuppressionService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.CampaignOutreachService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.EligibilityService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.ApprovalCheckService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.AutoApprovalService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.DeliveryFailureRuleService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachMessageService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.DeliveryFailureActionService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachImportExtension>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachAfterAcceptanceService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.ColdOutreachAssistantService>();
builder.Services.AddScoped<Portal.Web.Services.Outreach.OutreachDispatchService>();
builder.Services.AddScoped<Portal.Web.Services.Outreach.EmailLogService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachSettingsService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OptOutService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.SuppressionListService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.DeliveryProblemService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.ReviewQueueService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.ColdOutreachLimitsService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachNavigationService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.FollowUpScheduler>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.FollowUpReviewService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachReportService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachMarketService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachAnonymiser>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutreachRetentionService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.SubjectAccessService>();
// Daily retention job: preview mode (list and audit only) until a Super Admin switches it on.
builder.Services.AddHostedService<Portal.Web.BackgroundServices.OutreachRetentionBackgroundService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.OutcomeService>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Outreach.ColdOutreachReportService>();

// Public opt-out page (R20.13): a fixed window per client address. Behind Cloudflare the
// connection address is the edge, so the visitor's address comes from CF-Connecting-IP, which
// Cloudflare always overwrites; the origin firewall only admits Cloudflare. Without the header
// (local development) the connection address is used. The limit is configuration only (R36.2).
var optOutPermitsPerMinute = builder.Configuration
    .GetSection(Portal.Infrastructure.Services.Outreach.OutreachOptions.SectionName)
    .GetValue<int?>(nameof(Portal.Infrastructure.Services.Outreach.OutreachOptions.OptOutRateLimitPerMinute)) ?? 20;
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(Portal.Web.Controllers.OptOutController.RateLimitPolicy, httpContext =>
    {
        var cloudflareIp = httpContext.Request.Headers["CF-Connecting-IP"].ToString();
        var clientKey = !string.IsNullOrWhiteSpace(cloudflareIp)
            ? cloudflareIp.Trim()
            : httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(clientKey,
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Clamp(optOutPermitsPerMinute, 1, 10000),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
    // A rejected request records nothing and shows a plain "try again later" page (no cookies, no scripts).
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "text/html; charset=utf-8";
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        await context.HttpContext.Response.WriteAsync(
            "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<meta name=\"robots\" content=\"noindex\"><title>Please try again later</title></head>" +
            "<body style=\"font-family:'Segoe UI',Roboto,Arial,sans-serif;background:#F7FAFC;color:#0B1B28;padding:48px 16px;\">" +
            "<main style=\"max-width:560px;margin:0 auto;background:#fff;border-radius:24px;padding:32px;border:1px solid rgba(13,94,166,.10);\">" +
            "<h1 style=\"font-size:24px;margin:0 0 10px;\">Please try again later</h1>" +
            "<p>Too many requests came from your connection in a short time, so nothing was recorded. Please wait a minute and open the link again.</p>" +
            "</main></body></html>", cancellationToken);
    };
});
// Off unless OutreachOptions:EnableDispatcher is true and the options validate (R30.5).
builder.Services.AddHostedService<Portal.Web.BackgroundServices.OutreachDispatcherBackgroundService>();

builder.Services.AddScoped<Portal.Infrastructure.Repositories.Notification.NotificationOutboxRepository>(sp =>
    new Portal.Infrastructure.Repositories.Notification.NotificationOutboxRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<Portal.Infrastructure.Repositories.Notification.BusinessAssistantSettingRepository>(sp =>
    new Portal.Infrastructure.Repositories.Notification.BusinessAssistantSettingRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<Portal.Infrastructure.Repositories.Notification.AssistantOptOutRepository>(sp =>
    new Portal.Infrastructure.Repositories.Notification.AssistantOptOutRepository(sp.GetRequiredService<PortalDbContext>()));

builder.Services.AddSingleton<Portal.Infrastructure.Services.Notifications.IScheduleResolver>(sp =>
    new Portal.Infrastructure.Services.Notifications.ScheduleResolver(
        sp.GetRequiredService<Portal.Infrastructure.Services.Notifications.NotificationOptions>().DefaultTimeZoneWindowsId));
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.INotificationProducer, Portal.Infrastructure.Services.Notifications.NotificationProducer>();
builder.Services.AddScoped<Portal.Web.Services.Notifications.INotificationAdminAlertService, Portal.Web.Services.Notifications.NotificationAdminAlertService>();
builder.Services.AddHostedService<Portal.Web.BackgroundServices.NotificationDispatcherBackgroundService>();

// --- Digital Assistants (Scheduled Digests — Group 3) ---
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IOwnerEmailResolver, Portal.Infrastructure.Services.Notifications.OwnerEmailResolver>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IPortalUserEmailResolver, Portal.Infrastructure.Services.Notifications.PortalUserEmailResolver>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IAttentionItemBuilder, Portal.Infrastructure.Services.Notifications.AttentionItemBuilder>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IDigestRecipientResolver, Portal.Infrastructure.Services.Notifications.DigestRecipientResolver>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IDigestEnqueuer, Portal.Infrastructure.Services.Notifications.DigestEnqueuer>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IDigestComposer, Portal.Infrastructure.Services.Notifications.OutstandingBalanceDigestComposer>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IDigestComposer, Portal.Infrastructure.Services.Notifications.FinancialSnapshotComposer>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IDigestComposer, Portal.Infrastructure.Services.Notifications.DailyBriefComposer>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IDigestComposer, Portal.Infrastructure.Services.Notifications.VatReminderComposer>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IFanOutDigestComposer, Portal.Infrastructure.Services.Notifications.TaskMeetingReminderComposer>();
// Cold Outreach Daily Report (outreach R37): registered as itself too, for "Send a test now".
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.ColdOutreachDailyReportComposer>();
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IFanOutDigestComposer>(sp =>
    sp.GetRequiredService<Portal.Infrastructure.Services.Notifications.ColdOutreachDailyReportComposer>());
builder.Services.AddScoped<Portal.Infrastructure.Services.Notifications.IScheduledDigestRunner, Portal.Infrastructure.Services.Notifications.ScheduledDigestRunner>();
builder.Services.AddHostedService<Portal.Web.BackgroundServices.DigitalAssistantSchedulerBackgroundService>();

// Cash Flow Forecasting
builder.Services.AddScoped<ICashFlowService, CashFlowService>();

// --- reCAPTCHA ---
builder.Services.AddHttpClient<IReCaptchaService, ReCaptchaService>();

// --- Revenue Control ---
builder.Services.AddScoped<PaymentRepository>(sp =>
    new PaymentRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ICheckoutSessionExpireService, CheckoutSessionExpireService>();
builder.Services.AddScoped<IFinancialStatusEngine>(sp =>
    new FinancialStatusEngine(
        sp.GetRequiredService<PaymentRepository>(),
        sp.GetRequiredService<InvoiceRepository>(),
        sp.GetRequiredService<CreditNoteRepository>(),
        sp.GetRequiredService<ICheckoutSessionExpireService>()));
builder.Services.AddScoped<IPaymentService, PaymentService>();

builder.Services.AddScoped<IPaymentAllocationEngine>(sp =>
    new PaymentAllocationEngine(
        sp.GetRequiredService<PaymentRepository>(),
        sp.GetRequiredService<IFinancialStatusEngine>(),
        sp.GetRequiredService<IPaymentScheduleService>(),
        sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IDashboardService, DashboardService>();
builder.Services.AddScoped<IDashboardBriefingService, DashboardBriefingService>();
builder.Services.AddScoped<ISystemBriefingService, SystemBriefingService>();
builder.Services.AddScoped<IOnboardingService, OnboardingService>();
builder.Services.AddScoped<IReceivablesQueryService, ReceivablesQueryService>();
builder.Services.AddScoped<IVatIntegrationService, VatIntegrationService>();
builder.Services.AddSingleton<IInstalmentStatusEngine>(sp =>
    new InstalmentStatusEngine(TimeProvider.System));
builder.Services.AddSingleton<IInstalmentMatchingEngine, InstalmentMatchingEngine>();
builder.Services.AddScoped<IVatWarningService, VatWarningService>();
builder.Services.AddScoped<PaymentScheduleRepository>(sp =>
    new PaymentScheduleRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PaymentScheduleInstalmentRepository>(sp =>
    new PaymentScheduleInstalmentRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PaymentScheduleHistoryRepository>(sp =>
    new PaymentScheduleHistoryRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPaymentScheduleService, PaymentScheduleService>();

// --- Payment Schedule Overview ---
builder.Services.AddScoped<PaymentScheduleOverviewRepository>(sp =>
    new PaymentScheduleOverviewRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPaymentScheduleOverviewService, PaymentScheduleOverviewService>();

// --- Credit Notes ---
builder.Services.AddScoped<CreditNoteRepository>(sp =>
    new CreditNoteRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<CreditNoteLineRepository>(sp =>
    new CreditNoteLineRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<CreditNoteApplicationRepository>(sp =>
    new CreditNoteApplicationRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ICreditNoteService, CreditNoteService>();
builder.Services.AddScoped<ICreditNoteRenderer, CreditNoteRenderer>();

// --- Customer Purchases Dashboard ---
builder.Services.AddScoped<CustomerPurchasesRepository>(sp =>
    new CustomerPurchasesRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<FeatureInterestRepository>(sp =>
    new FeatureInterestRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ICustomerPurchasesService>(sp => new CustomerPurchasesService(
    sp.GetRequiredService<CustomerPurchasesRepository>(),
    sp.GetRequiredService<FeatureInterestRepository>(),
    sp.GetRequiredService<CustomerRepository>(),
    sp.GetRequiredService<ICurrentTenantService>(),
    TimeProvider.System,
    sp.GetRequiredService<ILogger<CustomerPurchasesService>>()));
builder.Services.AddScoped<ICustomerPurchasesExcelService, CustomerPurchasesExcelService>();
// --- Customer Statement ---
builder.Services.AddScoped<StatementRepository>(sp =>
    new StatementRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IStatementService, StatementService>();
builder.Services.AddScoped<IStatementRenderer, StatementRenderer>();

// --- Payment Receipts & Signatures ---
builder.Services.AddScoped<IProductInsightsService, ProductInsightsService>();
builder.Services.AddScoped<ExpenseCategoryTemplateRepository>(sp =>
    new ExpenseCategoryTemplateRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IExpenseCategoryTemplateService, ExpenseCategoryTemplateService>();
builder.Services.AddScoped<SignatureRepository>(sp =>
    new SignatureRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PaymentReceiptRepository>(sp =>
    new PaymentReceiptRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PaymentReceiptLineRepository>(sp =>
    new PaymentReceiptLineRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PaymentReceiptShareRepository>(sp =>
    new PaymentReceiptShareRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ISignatureService, SignatureService>();
builder.Services.AddScoped<IPaymentReceiptService, PaymentReceiptService>();

// --- Product Catalog ---
builder.Services.AddScoped<ProductRepository>(sp =>
    new ProductRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ProductPriceHistoryRepository>(sp =>
    new ProductPriceHistoryRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ProductPriceTierRepository>(sp =>
    new ProductPriceTierRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<ProductTypeRepository>(sp =>
    new ProductTypeRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IProductService, ProductService>();
builder.Services.AddScoped<IProductAutocompleteService, ProductAutocompleteService>();
builder.Services.AddScoped<IProductPriceTierService, ProductPriceTierService>();

// --- Audit & User Admin ---
builder.Services.AddScoped<AuditLogQueryRepository>(sp =>
    new AuditLogQueryRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IAuditLogQueryService, AuditLogQueryService>();
builder.Services.AddScoped<UserNameResolver>();
builder.Services.AddScoped<IActivitySummaryService, ActivitySummaryService>();
builder.Services.AddScoped<UserAdminRepository>(sp =>
    new UserAdminRepository(sp.GetRequiredService<MembershipDbContext>()));
builder.Services.AddScoped<IUserAdminService, UserAdminService>();

// --- System Logs (read-only, Portal.Logging database) ---
builder.Services.AddDbContext<LoggingDbContext>(options =>
{
    options.UseSqlServer(builder.Configuration.GetConnectionString("LoggingDb"));
    options.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
});
builder.Services.AddScoped<SystemLogQueryRepository>(sp =>
    new SystemLogQueryRepository(sp.GetRequiredService<LoggingDbContext>()));
builder.Services.AddScoped<ISystemLogQueryService, SystemLogQueryService>();

// --- Demo Access Invitations ---
builder.Services.AddScoped<DemoInvitationRepository>(sp =>
    new DemoInvitationRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IDemoInvitationService, DemoInvitationService>();

// --- Business Insights (SuperAdmin) ---
builder.Services.AddScoped<BusinessInsightsRepository>();
builder.Services.AddScoped<IBusinessInsightsService, BusinessInsightsService>();

// --- Storage Usage (per-business + SuperAdmin) ---
builder.Services.AddScoped<StorageUsageRepository>();
builder.Services.AddScoped<IStorageUsageService, StorageUsageService>();
// Phase 3: shared upload gate that hard-blocks over-cap uploads across all entry points.
builder.Services.AddScoped<IStorageLimitEnforcer, StorageLimitEnforcer>();
// Phase 4b: orphaned-file cleanup (detection/report-only; ships disabled).
builder.Services.AddScoped<OrphanedFileCleanupRepository>();
builder.Services.AddScoped<IOrphanedFileCleanupService, OrphanedFileCleanupService>();

// --- User Impersonation (SuperAdmin) ---
builder.Services.AddScoped<Portal.Web.Services.ImpersonationService>();

// --- Stripe Connect (Card Payments) ---
builder.Services.AddScoped<StripeConnectRepository>();
builder.Services.AddScoped<BusinessApiKeysRepository>();
builder.Services.AddScoped<IStripeConnectService, StripeConnectService>();
builder.Services.AddScoped<IStripeKeyEncryptionService, StripeKeyEncryptionService>();
builder.Services.AddScoped<IStripeKeyResolutionService, StripeKeyResolutionService>();

// --- Global Search ---
builder.Services.AddScoped<IGlobalSearchService, GlobalSearchService>();

// --- Payroll ---
builder.Services.Configure<Portal.Infrastructure.Models.PayrollSettings>(builder.Configuration.GetSection("Payroll"));
builder.Services.AddScoped<PayrollRepository>(sp =>
    new PayrollRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<PayslipEmailLogRepository>(sp =>
    new PayslipEmailLogRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IPayrollService, PayrollService>();
builder.Services.AddSingleton<IPayslipCalculationEngine, PayslipCalculationEngine>();
builder.Services.AddScoped<IPayslipRenderer, PayslipRenderer>();
builder.Services.AddScoped<IPayslipPdfService, PayslipPdfService>();
builder.Services.AddScoped<IPayslipEmailService, PayslipEmailService>();
builder.Services.AddScoped<IPayrollReportService, PayrollReportService>();
builder.Services.AddScoped<IPayslipPeriodStatusService, PayslipPeriodStatusService>();
builder.Services.AddScoped<IPayslipAuditService, PayslipAuditService>();
builder.Services.AddScoped<IPayrollPnlService, PayrollPnlService>();
builder.Services.AddScoped<IPayrollProgressNotifier, Portal.Web.Services.PayrollProgressNotifier>();

// --- Payroll Phase D ---
builder.Services.AddSingleton<IPayeCalculationService, PayeCalculationService>();
builder.Services.AddScoped<IPayslipCalculationOrchestrator, PayslipCalculationOrchestrator>();
builder.Services.AddScoped<IComplianceIntegrationService, ComplianceIntegrationService>();
builder.Services.AddScoped<ICountryTemplateService, CountryTemplateService>();

// --- Compliance Filings ---
builder.Services.AddScoped<ComplianceRepository>(sp =>
    new ComplianceRepository(sp.GetRequiredService<PortalDbContext>()));
builder.Services.AddScoped<IComplianceService, ComplianceService>();

// --- MVC ---
builder.Services.AddMemoryCache();
builder.Services.AddSignalR();
var mvcBuilder = builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add<Portal.Web.Filters.SetupWizardRedirectFilter>();
    options.Filters.Add<Portal.Web.Filters.SubscriptionWarningResultFilter>();
    options.Filters.Add<Portal.Web.Filters.DemoPermissionFilter>();
    options.Filters.Add<Portal.Web.Filters.PlanPermissionFilter>();
    options.Filters.Add<Portal.Web.Filters.UserPermissionFilter>();
})
.AddJsonOptions(options =>
{
    // Accept HTML time-input values ("HH:mm") as well as "HH:mm:ss" for TimeOnly binding.
    options.JsonSerializerOptions.Converters.Add(new Portal.Web.Json.FlexibleTimeOnlyJsonConverter());
    options.JsonSerializerOptions.Converters.Add(new Portal.Web.Json.FlexibleNullableTimeOnlyJsonConverter());
    // Accept HTML date-input values ("yyyy-MM-dd") and empty strings for DateOnly binding.
    options.JsonSerializerOptions.Converters.Add(new Portal.Web.Json.FlexibleDateOnlyJsonConverter());
    options.JsonSerializerOptions.Converters.Add(new Portal.Web.Json.FlexibleNullableDateOnlyJsonConverter());
});

if (builder.Environment.IsDevelopment())
{
    mvcBuilder.AddRazorRuntimeCompilation();
}

// --- Serilog SelfLog (must be before any Serilog configuration to capture config errors) ---
Serilog.Debugging.SelfLog.Enable(msg =>
    File.AppendAllText("logs/serilog-selflog-.txt", $"{DateTime.UtcNow:o} {msg}{Environment.NewLine}"));

// --- Serilog ---
builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "Portal.Web")
    .Enrich.WithCorrelationId()
    .Enrich.WithMachineName()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .WriteTo.File("logs/portal-.log",
        rollingInterval: RollingInterval.Day,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{CorrelationId}] [{UserId}] [{BusinessId}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.MSSqlServer(
        connectionString: context.Configuration.GetConnectionString("LoggingDb"),
        sinkOptions: new MSSqlServerSinkOptions
        {
            TableName = "Logs",
            SchemaName = "dbo",
            AutoCreateSqlTable = context.HostingEnvironment.IsDevelopment(),
            BatchPostingLimit = 50,
            BatchPeriod = TimeSpan.FromSeconds(5)
        },
        columnOptions: GetColumnOptions()));

var app = builder.Build();

// --- Seed Data (Development) ---
if (!app.Configuration.GetValue<bool>("SkipSeedData"))
{
    using (var scope = app.Services.CreateScope())
    {
        await Portal.Web.Data.SeedData.InitializeAsync(scope.ServiceProvider);
        await Portal.Web.Data.SeedDemoUser.InitializeAsync(scope.ServiceProvider);
    }
}

// --- Middleware Pipeline ---
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseStaticFiles();
app.UseSerilogRequestLogging();
app.UseRouting();
// After routing, so the [EnableRateLimiting] policy of the opt-out controller is known.
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<LoggingEnrichmentMiddleware>();

// Friendly handling for a stale antiforgery token on the login POST. A login form rendered for the
// anonymous user and then submitted after the user is already authenticated (back button, bfcache,
// double-submit, or a second tab) fails antiforgery validation with a 400 that persists on refresh.
// Instead of the raw 400, bounce to the dashboard (if now authenticated) or a clean login GET.
// Scoped ONLY to /Account/Login so genuine CSRF rejections elsewhere still surface as 400.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/Account/Login", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Redirect(context.User?.Identity?.IsAuthenticated == true ? "/" : "/Account/Login");
            return;
        }
        throw; // Any other antiforgery failure keeps the default 400 behaviour.
    }
});

app.MapHub<Portal.Web.Hubs.PayrollHub>("/hubs/payroll");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

// --- Serilog Column Options Helper ---
static ColumnOptions GetColumnOptions()
{
    var columnOptions = new ColumnOptions();

    // Remove Properties XML column — we use dedicated columns instead
    columnOptions.Store.Remove(StandardColumn.Properties);

    // Add custom columns for structured properties
    columnOptions.AdditionalColumns = new Collection<SqlColumn>
    {
        new SqlColumn { ColumnName = "CorrelationId", DataType = SqlDbType.NVarChar, DataLength = 128, AllowNull = true },
        new SqlColumn { ColumnName = "UserId", DataType = SqlDbType.NVarChar, DataLength = 450, AllowNull = true },
        new SqlColumn { ColumnName = "BusinessId", DataType = SqlDbType.Int, AllowNull = true },
        new SqlColumn { ColumnName = "SourceContext", DataType = SqlDbType.NVarChar, DataLength = 512, AllowNull = true },
        new SqlColumn { ColumnName = "RequestPath", DataType = SqlDbType.NVarChar, DataLength = 512, AllowNull = true },
        new SqlColumn { ColumnName = "MachineName", DataType = SqlDbType.NVarChar, DataLength = 128, AllowNull = true }
    };

    // Configure TimeStamp column
    columnOptions.TimeStamp.ConvertToUtc = true;

    return columnOptions;
}

// Make Program class accessible for WebApplicationFactory in integration tests
public partial class Program { }