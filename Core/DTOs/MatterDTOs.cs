using NexusHome.IoT.Core.Domain;

namespace NexusHome.IoT.Core.DTOs;

public class MatterDevice
{
    public ulong NodeId { get; set; }
    public uint VendorId { get; set; }
    public uint ProductId { get; set; }
    public uint DeviceType { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public ulong FabricId { get; set; }
    public List<uint> SupportedClusters { get; set; } = new();
    public MatterNetworkType NetworkType { get; set; }
    public bool IsOnline { get; set; }
    public DateTime CommissionedAt { get; set; }
    public DateTime LastSeen { get; set; }
}

public class MatterAttributeValue
{
    public bool Success { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    public object? Value { get; set; }
    public string? StringValue => Value?.ToString();
    public MatterAttributeType Type { get; set; }
}

public class MatterDeviceEventArgs : EventArgs
{
    public MatterDevice Device { get; set; } = null!;
}

public class MatterAttributeEventArgs : EventArgs
{
    public ulong NodeId { get; set; }
    public uint ClusterId { get; set; }
    public uint AttributeId { get; set; }
    public object? Value { get; set; }
    public DateTime Timestamp { get; set; }
}

public enum MatterNetworkType
{
    WiFi,
    Thread,
    Ethernet
}

public enum MatterAttributeType
{
    Boolean,
    Integer,
    UnsignedInteger,
    Float,
    String,
    OctetString,
    Array,
    Structure,
    Null
}
