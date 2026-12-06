namespace FileLibrary.Core;

public enum FoobarDeliveryState { Pending, Confirmed, Rejected, Uncertain }

public sealed record FoobarConnection(string FilePath, string ReceiverId, string PlaylistId);

public sealed record FoobarDeliveryReceipt(string BatchId, DateTime CreatedUtc, int Count,
    FoobarDeliveryState State, int Appended, int AlreadyPresent, string Detail);

public sealed partial class LibraryStore
{
    public const string FoobarConnectionFileName = "connect.afl";
    public const int MaxFoobarBatchSize = 100;
}
