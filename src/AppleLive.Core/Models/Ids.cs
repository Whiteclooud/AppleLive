namespace AppleLive.Core.Models;

public readonly record struct LibraryId(Guid Value)
{
    public static LibraryId New() => new(Guid.NewGuid());
    public string ShortString() => Value.ToString("N")[..8];
    public override string ToString() => Value.ToString("D");
}

public readonly record struct AssetId(Guid Value)
{
    public static AssetId New() => new(Guid.NewGuid());
    public string ShortString() => Value.ToString("N")[..8];
    public override string ToString() => Value.ToString("D");
}

public readonly record struct AssetFileId(Guid Value)
{
    public static AssetFileId New() => new(Guid.NewGuid());
    public string ShortString() => Value.ToString("N")[..8];
    public override string ToString() => Value.ToString("D");
}

public readonly record struct ImportJobId(Guid Value)
{
    public static ImportJobId New() => new(Guid.NewGuid());
    public string ShortString() => Value.ToString("N")[..8];
    public override string ToString() => Value.ToString("D");
}

public readonly record struct RestoreJobId(Guid Value)
{
    public static RestoreJobId New() => new(Guid.NewGuid());
    public string ShortString() => Value.ToString("N")[..8];
    public override string ToString() => Value.ToString("D");
}

public readonly record struct DeviceId(string Value)
{
    public override string ToString() => Value;
}

public readonly record struct DeviceResourceId(string Value)
{
    public override string ToString() => Value;
}
