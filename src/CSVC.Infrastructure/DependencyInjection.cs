using CSVC.Core.DamageReports;
using CSVC.UseCases.DamageReports;
using CSVC.Infrastructure.Storage;
using CSVC.Core.Common;
using CSVC.Infrastructure.Email;
using CSVC.Infrastructure.Security;
using CSVC.UseCases.Abstractions.Security;
using CSVC.UseCases.Accounts.Mapping;
using CSVC.Infrastructure.Health;
using CSVC.Infrastructure.Persistence;
using CSVC.Infrastructure.Persistence.Repositories;
using CSVC.UseCases.Abstractions.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using CSVC.Core.Devices;
using CSVC.Core.DeviceReceipts;
using CSVC.Core.DeviceLoans;
using CSVC.Core.DeviceTransfers;

namespace CSVC.Infrastructure;

public static class DependencyInjection
{
    private static readonly DatabaseEnumNameTranslator EnumNames = new();

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Database");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Configure ConnectionStrings:Database using user-secrets or environment variables.");
        }

        // Parse configuration now; never include credentials in errors or logs.
        var connection = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(connection.Host)
            || string.IsNullOrWhiteSpace(connection.Database)
            || string.IsNullOrWhiteSpace(connection.Username))
        {
            throw new InvalidOperationException("Database connection requires Host, Database and Username.");
        }

        services.AddDbContext<CsvcDbContext>(options => options.UseNpgsql(
            connectionString,
            postgres => postgres.CommandTimeout(30)
                .MapEnum<DamageReportIncidentType>("damage_report_incident_type", nameTranslator: EnumNames)
                .MapEnum<EntityStatus>("entity_status", nameTranslator: EnumNames)
                .MapEnum<AuditOutcome>("audit_outcome", nameTranslator: EnumNames)
                .MapEnum<DeviceCondition>("device_condition", nameTranslator: EnumNames)
                .MapEnum<DeviceCodeSource>("device_code_source", nameTranslator: EnumNames)
                .MapEnum<DeviceReceiptStatus>("device_receipt_status", nameTranslator: EnumNames)
                .MapEnum<DeviceLoanStatus>("device_loan_status", nameTranslator: EnumNames)
                .MapEnum<DeviceTransferStatus>("device_transfer_status", nameTranslator: EnumNames)));
        services.AddLogging();
        services.AddAutoMapper(_ => { }, typeof(AccountMappingProfile));
        services.AddScoped<IAccountTransaction, AccountTransaction>();
        services.AddScoped<IDepartmentTransaction, DepartmentTransaction>();
        services.AddScoped<ICategoryTransaction, CategoryTransaction>();
        services.AddScoped<ISupplierTransaction, SupplierTransaction>();
        services.AddScoped<IManufacturerTransaction, ManufacturerTransaction>();
        services.AddScoped<IAreaTransaction, AreaTransaction>();
        services.AddScoped<IDamageReportTransaction, DamageReportTransaction>();
        services.AddScoped<IDamageReportRepository, DamageReportRepository>();
        services.AddScoped<IDamageSessionRepository, DamageSessionRepository>();
        services.AddSingleton<IReportEvidenceStore, LocalReportEvidenceStore>();
        services.AddScoped<CSVC.UseCases.Inventories.IEquipmentInventoryRepository, EquipmentInventoryRepository>();
        services.AddScoped<IInventoryTransaction, InventoryTransaction>();
        services.AddScoped<IBusinessCodeGenerator, BusinessCodeGenerator>();
        services.AddScoped<IAccountPasswordHasher, AccountPasswordHasher>();
        services.AddScoped<IPasswordResetSender, SmtpPasswordResetSender>();
        services.AddScoped<ISessionValidator, DatabaseSessionValidator>();
        services.AddScoped(typeof(IRepository<>), typeof(GenericRepository<>));
        services.AddScoped<IRoleRepository, RoleRepository>();
        services.AddScoped<IDepartmentRepository, DepartmentRepository>();
        services.AddScoped<IDepartmentHistoryRepository, DepartmentHistoryRepository>();
        services.AddScoped<IUserProfileRepository, UserProfileRepository>();
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<IAccountHistoryRepository, AccountHistoryRepository>();
        services.AddScoped<IAuthSessionRepository, AuthSessionRepository>();
        services.AddScoped<IAuthHistoryRepository, AuthHistoryRepository>();
        services.AddScoped<IAuthLoginThrottleRepository, AuthLoginThrottleRepository>();
        services.AddScoped<IPasswordResetRequestRepository, PasswordResetRequestRepository>();
        services.AddScoped<IAreaRepository, AreaRepository>();
        services.AddScoped<IAreaHistoryRepository, AreaHistoryRepository>();
        services.AddScoped<IDeviceCategoryRepository, DeviceCategoryRepository>();
        services.AddScoped<ICategoryHistoryRepository, CategoryHistoryRepository>();
        services.AddScoped<ISupplierRepository, SupplierRepository>();
        services.AddScoped<ISupplierHistoryRepository, SupplierHistoryRepository>();
        services.AddScoped<IManufacturerRepository, ManufacturerRepository>();
        services.AddScoped<IManufacturerHistoryRepository, ManufacturerHistoryRepository>();
        services.AddScoped<IDeviceRepository, DeviceRepository>();
        services.AddScoped<IDeviceDisposalRepository, DeviceDisposalRepository>();
        services.AddScoped<IDeviceIdentityRepository, DeviceIdentityRepository>();
        services.AddScoped<IDeviceHistoryRepository, DeviceHistoryRepository>();
        services.AddScoped<IDeviceOperationHoldRepository, DeviceOperationHoldRepository>();
        services.AddScoped<IDeviceReceiptRepository, DeviceReceiptRepository>();
        services.AddScoped<IDeviceReceiptItemRepository, DeviceReceiptItemRepository>();
        services.AddScoped<IDeviceReceiptHistoryRepository, DeviceReceiptHistoryRepository>();
        services.AddScoped<IDeviceLoanRepository, DeviceLoanRepository>();
        services.AddScoped<IDeviceLoanItemRepository, DeviceLoanItemRepository>();
        services.AddScoped<IDeviceLoanHistoryRepository, DeviceLoanHistoryRepository>();
        services.AddScoped<IDeviceTransferRepository, DeviceTransferRepository>();
        services.AddScoped<IDeviceTransferItemRepository, DeviceTransferItemRepository>();
        services.AddScoped<IDeviceTransferHistoryRepository, DeviceTransferHistoryRepository>();
        services.AddScoped<CSVC.UseCases.Maintenance.IMaintenanceScheduleRepository, MaintenanceScheduleRepository>();
        services.AddScoped<IServiceOrderRepository, ServiceOrderRepository>();
        services.AddScoped<CSVC.UseCases.ProcurementRequests.IPmmsRequestSource, CSVC.Infrastructure.ProcurementRequests.SimulatedPmmsSource>();
        services.AddScoped<CSVC.UseCases.ProcurementRequests.IProcurementRequestRepository, ProcurementRequestRepository>();
        services.AddScoped<CSVC.UseCases.RepairRequests.IRepairTaskRepository, RepairTaskRepository>();
        services.AddScoped<CSVC.UseCases.RepairRequests.IRepairRequestSearchRepository, RepairRequestSearchRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<CSVC.UseCases.History.IActivityHistoryRepository, ActivityHistoryRepository>();
        services.AddScoped<CSVC.UseCases.Materials.IMaterialStore, MaterialStore>();
        services.AddHealthChecks().AddCheck<DatabaseHealthCheck>(
            "postgresql", tags: ["ready"], timeout: TimeSpan.FromSeconds(5));

        return services;
    }
}
