using System.Text.Json;
using FileLibrary.Core;

// End-to-end driver uses a separate portable player with the matching QA marker.
internal static class FoobarDeliveryAcceptance
{
    internal static async Task Run(string[] args)
    {
        if (args.Length < 3) throw new ArgumentException("Pass the QA player directory, separate test database directory, and action.");
        var player = Path.GetFullPath(args[0]);
        var db = Path.GetFullPath(args[1]);
        var profile = Path.Combine(player, "profile");
        var fixture = Path.Combine(profile, "afl-qa");
        var connect = Path.Combine(profile, "aggregate-file-library", LibraryStore.FoobarConnectionFileName);
        if (File.ReadAllText(Path.Combine(fixture, "enable.txt")).Trim() != "AFL-FOOBAR-TEST" ||
            !File.Exists(Path.Combine(player, "portable_mode_enabled")) ||
            !db.StartsWith(Path.GetDirectoryName(player)! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            db == player || db.StartsWith(player + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Refusing a non-isolated player or database.");
        SafePath.EnsureNoReparsePoints(fixture);
        var clock = new TestClock();
        using var store = new LibraryStore(db, clock: clock);
        object result;
        switch (args[2])
        {
            case "seed":
                var source = store.AddSource(store.AddNode("foobar QA").Id, fixture);
                store.SetAudioInboxSource(source.Id, true);
                await store.ScanSourceAsync(source.Id);
                var audio = store.Search(new(Kind: "audio")).Items;
                if (store.AddExistingAudioToInbox(audio.Select(item => item.Id)) != audio.Count)
                    throw new InvalidOperationException("Failed to prepare all synthetic audio.");
                for (int i = 0; i < 3; ++i)
                {
                    clock.Advance();
                    await store.CheckPendingAudioAsync();
                }
                var review = store.GetAudioInboxEntries().Where(entry => entry.State == AudioInboxState.NeedsReview).Select(entry => entry.Id).ToArray();
                if (store.ActOnAudioInbox(review, AudioInboxAction.Confirm) != audio.Count)
                    throw new InvalidOperationException("Synthetic audio did not become ready.");
                result = new { ready = review.Length, core = typeof(LibraryStore).Assembly.Location };
                break;
            case "connect":
                result = store.SetFoobarConnection(connect);
                break;
            case "queue":
                var byName = store.GetAudioInboxEntries().ToDictionary(entry => entry.Name, StringComparer.Ordinal);
                result = store.QueueFoobarDelivery(args[3..].Select(name => byName[name].Id).ToArray());
                break;
            case "receipts":
                result = store.RefreshFoobarDeliveries();
                break;
            default:
                throw new ArgumentException($"Unknown action {args[2]}.");
        }
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now = now.AddSeconds(4);
    }
}
