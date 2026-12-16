namespace CSVC.Core.Devices;

public enum DeviceCondition
{
    Good,
    Damaged,
    Missing
}

public enum DeviceOperationKind
{
    Receipt,
    Loan,
    Transfer,
    ServiceOrder,
    Procurement,
    Disposal
}

public enum DeviceCodeSource
{
    Manual,
    Generated
}

public enum DeviceUseState { Unspecified, InStorage, InUse }
