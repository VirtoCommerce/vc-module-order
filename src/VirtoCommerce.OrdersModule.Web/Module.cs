using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VirtoCommerce.NotificationsModule.Core.Services;
using VirtoCommerce.NotificationsModule.TemplateLoader.FileSystem;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Events;
using VirtoCommerce.OrdersModule.Core.Extensions;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Notifications;
using VirtoCommerce.OrdersModule.Core.Search.Indexed;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Authorization;
using VirtoCommerce.OrdersModule.Data.ExportImport;
using VirtoCommerce.OrdersModule.Data.Handlers;
using VirtoCommerce.OrdersModule.Data.Jobs;
using VirtoCommerce.OrdersModule.Data.MySql;
using VirtoCommerce.OrdersModule.Data.PostgreSql;
using VirtoCommerce.OrdersModule.Data.Repositories;
using VirtoCommerce.OrdersModule.Data.Search.Indexed;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.OrdersModule.Data.SqlServer;
using VirtoCommerce.OrdersModule.Web.Extensions;
using VirtoCommerce.OrdersModule.Web.JsonConverters;
using VirtoCommerce.OrdersModule.Web.Pdf;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.DynamicProperties;
using VirtoCommerce.Platform.Core.Events;
using VirtoCommerce.Platform.Core.ExportImport;
using VirtoCommerce.Platform.Core.Jobs;
using VirtoCommerce.Platform.Core.Modularity;
using VirtoCommerce.Platform.Core.Security;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.Platform.Core.Settings.Events;
using VirtoCommerce.Platform.Data.Extensions;
using VirtoCommerce.Platform.Data.MySql.Extensions;
using VirtoCommerce.Platform.Data.PostgreSql.Extensions;
using VirtoCommerce.Platform.Data.SqlServer.Extensions;
using VirtoCommerce.SearchModule.Core.Model;
using VirtoCommerce.SearchModule.Core.Services;
using VirtoCommerce.StoreModule.Core.Model;

namespace VirtoCommerce.OrdersModule.Web
{
    public class Module : IModule, IExportSupport, IImportSupport, IHasConfiguration
    {
        private IApplicationBuilder _appBuilder;

        public ManifestModuleInfo ModuleInfo { get; set; }
        public IConfiguration Configuration { get; set; }

        public void Initialize(IServiceCollection serviceCollection)
        {
            var databaseProvider = Configuration.GetValue("DatabaseProvider", "SqlServer");

            serviceCollection.AddDbContext<OrderDbContext>(options =>
            {
                var connectionString = Configuration.GetConnectionString(ModuleInfo.Id) ?? Configuration.GetConnectionString("VirtoCommerce");

                switch (databaseProvider)
                {
                    case "MySql":
                        options.UseMySqlDatabase(connectionString, typeof(MySqlDataAssemblyMarker), Configuration);
                        break;
                    case "PostgreSql":
                        options.UsePostgreSqlDatabase(connectionString, typeof(PostgreSqlDataAssemblyMarker), Configuration);
                        break;
                    default:
                        options.UseSqlServerDatabase(connectionString, typeof(SqlServerDataAssemblyMarker), Configuration);
                        break;
                }
            });

            serviceCollection.AddValidators();

            serviceCollection.AddTransient<IOrderRepository, OrderRepository>();
            serviceCollection.AddTransient<Func<IOrderRepository>>(provider => () => provider.CreateScope().ServiceProvider.GetRequiredService<IOrderRepository>());
            serviceCollection.AddTransient<ICustomerOrderSearchService, CustomerOrderSearchService>();
            serviceCollection.AddTransient<ICustomerOrderService, CustomerOrderService>();
            serviceCollection.AddTransient<ICustomerOrderDataProtectionService, CustomerOrderDataProtectionService>();
            serviceCollection.AddTransient<IPaymentDataProtectionService, PaymentDataProtectionService>();
            serviceCollection.AddTransient<IShipmentDataProtectionService, ShipmentDataProtectionService>();
            serviceCollection.AddTransient<IMemberOrdersService, CustomerOrderService>();
            serviceCollection.AddTransient<IPaymentSearchService, PaymentSearchService>();
            serviceCollection.AddTransient<IPaymentService, PaymentService>();
            serviceCollection.AddTransient<IShipmentService, ShipmentService>();
            serviceCollection.AddTransient<IShipmentSearchService, ShipmentSearchService>();
            serviceCollection.AddTransient<ICustomerOrderBuilder, CustomerOrderBuilder>();
            serviceCollection.AddTransient<ICustomerOrderTotalsCalculator, DefaultCustomerOrderTotalsCalculator>();
            serviceCollection.AddTransient<ICustomerOrderPaymentService, CustomerOrderPaymentService>();
            serviceCollection.AddTransient<OrderExportImport>();
            serviceCollection.AddTransient<AdjustInventoryOrderChangedEventHandler>();
            serviceCollection.AddTransient<CancelPaymentOrderChangedEventHandler>();
            serviceCollection.AddTransient<RefundChangedOrderChangedEventHandler>();
            serviceCollection.AddTransient<LogChangesOrderChangedEventHandler>();
            serviceCollection.AddTransient<IndexCustomerOrderChangedEventHandler>();
            serviceCollection.AddTransient<IPaymentFlowService, PaymentFlowService>();
            serviceCollection.AddTransient<SendNotificationsOrderChangedEventHandler>();

            // None of these is triggerable by name: each acts on a caller-supplied payload with real side effects -
            // stock reservations, payment voids and refunds, customer emails, and audit-log rows whose Id would take
            // ChangeLogService.SaveChangesAsync's Patch branch and overwrite an existing entry.
            serviceCollection.AddBackgroundJob<AdjustInventoryJobHandler, AdjustInventoryJobPayload>(triggerable: false);
            serviceCollection.AddBackgroundJob<CancelPaymentJobHandler, CancelPaymentJobPayload>(triggerable: false);
            serviceCollection.AddBackgroundJob<RefundChangedJobHandler, RefundChangedJobPayload>(triggerable: false);
            serviceCollection.AddBackgroundJob<LogOrderChangesJobHandler, LogOrderChangesJobPayload>(triggerable: false);
            serviceCollection.AddBackgroundJob<SendOrderNotificationsJobHandler, SendOrderNotificationsJobPayload>(triggerable: false);
            serviceCollection.AddTransient<PolymorphicOperationJsonConverter>();
            serviceCollection.AddTransient<IAuthorizationHandler, OrderAuthorizationHandler>();
            serviceCollection.AddTransient<IPaymentRequestConverter, PaymentRequestDefaultConverter>();

            serviceCollection.AddTransient<IPurchasedProductsService, PurchasedProductsService>();
            serviceCollection.AddTransient<PurchasedProductsChangesProvider>();
            serviceCollection.AddTransient<PurchasedProductsDocumentBuilder>();
            serviceCollection.AddTransient<PurchasedProductsIndexConfigurator>();
            serviceCollection.AddTransient<IndexPurchasedProductsCustomerOrderChangedEventHandler>();
            serviceCollection.AddTransient<PurchasedProductIndexationSettingChangedEventHandler>();

            serviceCollection.AddSingleton<IPdfConversionRunner>(provider =>
            {
                var workerDllPath = Path.Combine(ModuleInfo.FullPhysicalPath, "PdfWorker", "VirtoCommerce.OrdersModule.PdfWorker.dll");
                var maxConcurrentConversions = provider.GetRequiredService<IOptions<HtmlToPdfOptions>>().Value.MaxConcurrentConversions;
                var logger = provider.GetRequiredService<ILogger<ProcessPdfConversionRunner>>();
                return new ProcessPdfConversionRunner(workerDllPath, maxConcurrentConversions, logger);
            });
            // Lazy<IPdfConversionRunner>, not the interface itself: OrderModuleController takes this lazily (see
            // its constructor's own comment) specifically so the factory above - and the options validation it
            // triggers by reading IOptions<HtmlToPdfOptions>.Value - only runs when GeneratePdf actually
            // dereferences .Value, not merely because the controller itself was constructed.
            serviceCollection.AddSingleton(provider => new Lazy<IPdfConversionRunner>(provider.GetRequiredService<IPdfConversionRunner>));
            serviceCollection.AddOptions<HtmlToPdfOptions>()
                .Configure<IConfiguration>((opts, config) =>
                {
                    config.GetSection("HtmlToPdf").Bind(opts);
                })
                .Validate(opts => opts.ConversionTimeout > TimeSpan.Zero, "HtmlToPdf:ConversionTimeout must be a positive timeout.")
                // A config binder reads a bare number like "60" as 60 days, not 60 seconds - the kind of typo
                // this value can't otherwise reject, since it is still "positive". An upper bound well below
                // CancellationTokenSource's own ~49.7-day ceiling (its constructor throws past that, since it
                // stores the delay as milliseconds in a uint) turns a mistyped value into a clear validation
                // error instead of ArgumentOutOfRangeException from deep inside a conversion. This still isn't
                // caught at application startup - IPdfConversionRunner is resolved lazily (see
                // OrderModuleController's own Lazy<IPdfConversionRunner> constructor parameter), so the error
                // surfaces only on the first invoice request, not before - but still before that request's own
                // worker process is ever started: GeneratePdf reads HtmlToPdfOptions.Value (triggering this
                // validation) while building the conversion's settings, strictly before it calls
                // IPdfConversionRunner.ConvertAsync, which is the only thing that launches a worker process.
                .Validate(opts => opts.ConversionTimeout < TimeSpan.FromHours(24), "HtmlToPdf:ConversionTimeout must be less than 24 hours.")
                .Validate(opts => opts.MaxConcurrentConversions > 0, "HtmlToPdf:MaxConcurrentConversions must be a positive number.");

            serviceCollection.AddTransient<IIndexedCustomerOrderSearchService, IndexedCustomerOrderSearchService>();

            switch (databaseProvider)
            {
                case "PostgreSql":
                    serviceCollection.AddTransient<ICustomerOrderStatisticService, PostgreSqlCustomerOrderStatisticService>();
                    break;
                default:
                    serviceCollection.AddTransient<ICustomerOrderStatisticService, CustomerOrderStatisticService>();
                    break;
            }

            if (Configuration.IsOrderFullTextSearchEnabled())
            {
                serviceCollection.AddTransient<CustomerOrderSearchRequestBuilder>();

                serviceCollection.AddSingleton<CustomerOrderChangesProvider>();
                serviceCollection.AddSingleton<CustomerOrderDocumentBuilder>();

                serviceCollection.AddSingleton(provider => new IndexDocumentConfiguration
                {
                    DocumentType = ModuleConstants.OrderIndexDocumentType,
                    DocumentSource = new IndexDocumentSource
                    {
                        ChangesProvider = provider.GetService<CustomerOrderChangesProvider>(),
                        DocumentBuilder = provider.GetService<CustomerOrderDocumentBuilder>(),
                    },
                });
            }

            serviceCollection.AddOptions<PaymentDistributedLockOptions>().Bind(Configuration.GetSection("Orders:PaymentDistributedLockOptions")).ValidateDataAnnotations();
        }

        public void PostInitialize(IApplicationBuilder appBuilder)
        {
            _appBuilder = appBuilder;

            var loggerFactory = appBuilder.ApplicationServices.GetRequiredService<ILoggerFactory>();
            LocalDenyProxy.Initialize(loggerFactory.CreateLogger(typeof(LocalDenyProxy).FullName));
            LocalFilteringProxy.Initialize(loggerFactory.CreateLogger(typeof(LocalFilteringProxy).FullName));

            // A conversion's own scoped work directory is deleted once ConvertCoreAsync finishes - but only by
            // that same platform process. If the platform crashes or is killed outright while a conversion is in
            // flight, its still-running worker process finishes the conversion on its own and exits normally,
            // leaving the invoice's HTML and rendered PDF behind in the shared system temp folder indefinitely,
            // with nothing left to ever clean it up. Age-gated, not "every directory found here is a leftover":
            // with two platform instances (or an IIS recycle starting a new process before the old one has fully
            // stopped) sharing the same system temp folder, a directory here can legitimately belong to a
            // conversion that is still genuinely in flight on another process.
            CleanUpStaleScopedTempDirectories(loggerFactory.CreateLogger(typeof(Module).FullName));

            var dynamicPropertyRegistrar = appBuilder.ApplicationServices.GetRequiredService<IDynamicPropertyRegistrar>();
            dynamicPropertyRegistrar.RegisterType<CustomerOrder>();
            dynamicPropertyRegistrar.RegisterType<PaymentIn>();
            dynamicPropertyRegistrar.RegisterType<Shipment>();
            dynamicPropertyRegistrar.RegisterType<Capture>();
            dynamicPropertyRegistrar.RegisterType<Refund>();
            dynamicPropertyRegistrar.RegisterType<LineItem>();

            var fullTextSearchEnabled = Configuration.IsOrderFullTextSearchEnabled();
            var settingsRegistrar = appBuilder.ApplicationServices.GetRequiredService<ISettingsRegistrar>();
            var settings = ModuleConstants.Settings.General.AllSettings;

            if (fullTextSearchEnabled)
            {
                //Register indexation settings
                settings = settings.Union(ModuleConstants.Settings.IndexationSettings);
            }

            settingsRegistrar.RegisterSettings(settings, ModuleInfo.Id);
            //Register store level settings
            settingsRegistrar.RegisterSettingsForType(ModuleConstants.Settings.StoreLevelSettings, nameof(Store));

            var permissionsRegistrar = appBuilder.ApplicationServices.GetRequiredService<IPermissionsRegistrar>();
            permissionsRegistrar.RegisterPermissions(ModuleInfo.Id, "Orders", ModuleConstants.Security.Permissions.AllPermissions);

            AbstractTypeFactory<PermissionScope>.RegisterType<OnlyOrderResponsibleScope>();
            AbstractTypeFactory<PermissionScope>.RegisterType<OrderSelectedStoreScope>();

            permissionsRegistrar.WithAvailabeScopesForPermissions(new[]
            {
                ModuleConstants.Security.Permissions.Read,
                ModuleConstants.Security.Permissions.Update,
                ModuleConstants.Security.Permissions.Delete,
            }, new OnlyOrderResponsibleScope(), new OrderSelectedStoreScope());

            appBuilder.RegisterEventHandler<OrderChangedEvent, AdjustInventoryOrderChangedEventHandler>();
            appBuilder.RegisterEventHandler<OrderChangedEvent, CancelPaymentOrderChangedEventHandler>();
            appBuilder.RegisterEventHandler<OrderChangedEvent, RefundChangedOrderChangedEventHandler>();
            appBuilder.RegisterEventHandler<OrderChangedEvent, LogChangesOrderChangedEventHandler>();
            appBuilder.RegisterEventHandler<OrderChangedEvent, SendNotificationsOrderChangedEventHandler>();
            appBuilder.RegisterEventHandler<OrderChangedEvent, IndexCustomerOrderChangedEventHandler>();
            appBuilder.RegisterEventHandler<OrderChangedEvent, IndexPurchasedProductsCustomerOrderChangedEventHandler>();
            appBuilder.RegisterEventHandler<ObjectSettingChangedEvent, PurchasedProductIndexationSettingChangedEventHandler>();

            if (fullTextSearchEnabled)
            {
                var searchRequestBuilderRegistrar = appBuilder.ApplicationServices.GetService<ISearchRequestBuilderRegistrar>();
                searchRequestBuilderRegistrar.Register(ModuleConstants.OrderIndexDocumentType, appBuilder.ApplicationServices.GetService<CustomerOrderSearchRequestBuilder>);
            }

            using (var serviceScope = appBuilder.ApplicationServices.CreateScope())
            {
                var databaseProvider = Configuration.GetValue("DatabaseProvider", "SqlServer");
                var dbContext = serviceScope.ServiceProvider.GetRequiredService<OrderDbContext>();

                if (databaseProvider == "SqlServer")
                {
                    dbContext.Database.MigrateIfNotApplied(MigrationName.GetUpdateV2MigrationName(ModuleInfo.Id));
                }
                dbContext.Database.Migrate();
            }

            var notificationRegistrar = appBuilder.ApplicationServices.GetService<INotificationRegistrar>();
            var defaultTemplatesDirectory = Path.Combine(ModuleInfo.FullPhysicalPath, "NotificationTemplates");
            notificationRegistrar.RegisterNotification<CancelOrderEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);
            notificationRegistrar.RegisterNotification<InvoiceEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);
            notificationRegistrar.RegisterNotification<NewOrderStatusEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);
            notificationRegistrar.RegisterNotification<OrderCreateEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);
            notificationRegistrar.RegisterNotification<OrderPaidEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);
            notificationRegistrar.RegisterNotification<OrderSentEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);
            notificationRegistrar.RegisterNotification<PaymentStatusChangedEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);
            notificationRegistrar.RegisterNotification<ShipmentStatusChangedEmailNotification>().WithTemplatesFromPath(defaultTemplatesDirectory);

            // enable polymorphic types in API controller methods
            var mvcJsonOptions = appBuilder.ApplicationServices.GetService<IOptions<MvcNewtonsoftJsonOptions>>();
            mvcJsonOptions.Value.SerializerSettings.Converters.Add(appBuilder.ApplicationServices.GetService<PolymorphicOperationJsonConverter>());

            // Purchased products indexing
            var moduleConfigurator = appBuilder.ApplicationServices.GetService<PurchasedProductsIndexConfigurator>();
            moduleConfigurator.Configure().GetAwaiter().GetResult();
        }

        public void Uninstall()
        {
        }

        // Matches the prefix ProcessPdfConversionRunner.ConvertCoreAsync passes to Directory.CreateTempSubdirectory.
        private const string ScopedTempDirectoryPrefix = "vc-invoice-pdf-";

        // The validation above caps ConversionTimeout at 24 hours, so no legitimately-still-running conversion -
        // on this process or another instance/process sharing the same temp folder - can be older than that
        // worst case plus a safety margin. Each conversion also keeps touching its own directory for as long as
        // it is genuinely active (its worker's TMP/TEMP/TMPDIR point at it, so wkhtmltopdf's own temp files land
        // there throughout the conversion - see ProcessPdfConversionRunner.ConvertCoreAsync), so only a
        // directory whose last write is this old can safely be assumed abandoned.
        private static readonly TimeSpan StaleScopedTempDirectoryAge = TimeSpan.FromHours(25);

        // Internal (not private) and parameterized, so a test can exercise this against an isolated directory
        // with a short staleness threshold instead of the real system temp folder and a 25-hour wait.
        internal static void CleanUpStaleScopedTempDirectories(ILogger logger, string tempRoot = null, TimeSpan? staleAfter = null)
        {
            var root = tempRoot ?? Path.GetTempPath();
            var threshold = staleAfter ?? StaleScopedTempDirectoryAge;

            string[] candidateDirectories;
            try
            {
                candidateDirectories = Directory.GetDirectories(root, $"{ScopedTempDirectoryPrefix}*");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Failed to enumerate stale invoice PDF work directories under {TempPath}.", root);
                return;
            }

            foreach (var directory in candidateDirectories)
            {
                try
                {
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) < threshold)
                    {
                        continue;
                    }

                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Failed to remove stale invoice PDF work directory {Directory}.", directory);
                }
            }
        }

        public async Task ExportAsync(Stream outStream, ExportImportOptions options, Action<ExportImportProgressInfo> progressCallback, CancellationToken cancellationToken)
        {
            using var serviceScope = _appBuilder.ApplicationServices.CreateScope();
            await serviceScope.ServiceProvider.GetRequiredService<OrderExportImport>().DoExportAsync(outStream, progressCallback, cancellationToken);
        }

        public async Task ImportAsync(Stream inputStream, ExportImportOptions options, Action<ExportImportProgressInfo> progressCallback, CancellationToken cancellationToken)
        {
            using var serviceScope = _appBuilder.ApplicationServices.CreateScope();
            await serviceScope.ServiceProvider.GetRequiredService<OrderExportImport>().DoImportAsync(inputStream, progressCallback, cancellationToken);
        }
    }
}
