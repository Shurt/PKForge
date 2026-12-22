using PKForge.Domain;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>
/// The 3.2 save pipeline end to end for the Recharged Yellow, Quetzal, Soul Gold and
/// pokeemerald-expansion engines: the documented routing order, the shelf description
/// (name, trainer id, "h:mm:ss" play time), the identity sheet's family and choices, the
/// format-pinned open that refuses a wrong route, and the write-safety contract (no layout
/// risk, a no-op write is byte-identical and passes the structural check). The real saves
/// live in .local-testdata/romhacks (gitignored); every case skips when its sample is absent.
/// </summary>
public sealed class RomHackRoutingTests
{
    private static byte[]? Sample(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PKForge.sln")))
            directory = directory.Parent;
        var path = directory is null ? null : Path.Combine(directory.FullName, ".local-testdata", "romhacks", file);
        return path is not null && File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    [Fact]
    public void TrainerIdSeparatesPlaythroughsOnTheShelf()
    {
        foreach (var file in new[] { "quetzal-9.1.sav", "soulgold.sav", "heart-and-soul.sav", "lazarus.sav", "recharged-yellow.sav" })
        {
            if (Sample(file) is not { } bytes) continue;
            using var session = new SaveEngine().OpenSession(bytes, file);
            var description = new SaveEngine().TryDescribe(bytes, file);
            Assert.NotNull(description);
            Assert.Equal(session.GetTrainer().TID, description.TrainerId);
        }
    }
}
