using CSVC.UseCases.Accounts;
using CSVC.UseCases.Authentication;
using CSVC.UseCases.Accounts.Mapping;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CSVC.UseCases;

public static class DependencyInjection
{
    public static IServiceCollection AddUseCases(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<Materials.MaterialAccess>();
        services.AddScoped<Materials.IMaterialService, Materials.MaterialService>();
        services.AddScoped<Materials.IMaterialWorkflow, Materials.MaterialWorkflow>();
        services.AddAutoMapper(_ => { }, typeof(AccountMappingProfile));
        services.AddScoped<DamageReports.IDamageReportService, DamageReports.DamageReportService>();
        services.AddScoped<DeviceDisposals.IDeviceDisposalService, DeviceDisposals.DeviceDisposalService>();
        services.AddScoped<DeviceDisposals.DeviceDisposalAccess>();
        services.AddScoped<DeviceDisposals.DeviceDisposalWrite>();
        services.AddScoped<DeviceDisposals.DeviceDisposalEligibility>();
        services.AddScoped<Inventories.IInventoryService, Inventories.InventoryService>();
        services.AddScoped<RepairRequests.RepairRequestService>();
        services.AddScoped<ProcurementRequests.IProcurementRequestService, ProcurementRequests.ProcurementRequestService>();
        services.AddScoped<ProcurementRequests.IProcurementWorkflow, ProcurementRequests.ProcurementWorkflow>();
        services.AddScoped<ProcurementRequests.IRequestAssignmentPolicy, ProcurementRequests.RequestAssignmentPolicy>();
        services.AddScoped<IAccountService, AccountService>();
        services.AddScoped<Settings.IEquipmentSettingsService, Settings.EquipmentSettingsService>();
        services.AddScoped<Settings.IEquipmentDepartmentPolicy, Settings.EquipmentDepartmentPolicy>();
        services.AddScoped<Departments.IDepartmentService, Departments.DepartmentService>();
        services.AddScoped<DeviceCategories.ICategoryService, DeviceCategories.CategoryService>();
        services.AddScoped<Suppliers.ISupplierService, Suppliers.SupplierService>();
        services.AddScoped<Manufacturers.IManufacturerService, Manufacturers.ManufacturerService>();
        services.AddScoped<Areas.IAreaService, Areas.AreaService>();
        services.AddScoped<Maintenance.MaintenanceScheduleService>();
        services.AddScoped<Devices.IDeviceService, Devices.DeviceService>();
        services.AddScoped<Devices.IDeviceReservationPolicy, Devices.DeviceReservationPolicy>();
        services.AddScoped<DeviceReceipts.IDeviceReceiptService, DeviceReceipts.DeviceReceiptService>();
        services.AddScoped<DeviceLoans.IDeviceLoanService, DeviceLoans.DeviceLoanService>();
        services.AddScoped<DeviceTransfers.IDeviceTransferService, DeviceTransfers.DeviceTransferService>();
        services.AddScoped<ServiceOrders.IServiceOrderService, ServiceOrders.ServiceOrderService>();
        services.AddScoped<History.IHistoryService, History.HistoryService>();
        services.AddScoped<IAccountAuthenticationService, AccountAuthenticationService>();
        services.AddScoped<ISessionLifecycle, SessionLifecycle>();
        services.AddScoped<ISessionExpirationService, SessionExpirationService>();
        return services;
    }
}
