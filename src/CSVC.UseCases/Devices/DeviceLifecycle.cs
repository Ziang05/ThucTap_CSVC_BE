using CSVC.UseCases.Exceptions;

namespace CSVC.UseCases.Devices;

internal static class DeviceLifecycle
{
    public static void RequireNotDisposed(DateTimeOffset? disposedAt)
    {
        if (disposedAt.HasValue)
            throw new UseCaseException(FailureKind.Conflict, "DEVICE_DISPOSED", "The device has been disposed.");
    }
}
