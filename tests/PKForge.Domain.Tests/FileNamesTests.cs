using Xunit;

namespace PKForge.Domain.Tests;

public sealed class FileNamesTests
{
    [Theory]
    [InlineData("game.sav", new string[0], "game.sav")]
    [InlineData("game.sav", new[] { "GAME.SAV" }, "game (copy).sav")]
    [InlineData("game.sav", new[] { "game.sav", "game (copy).sav" }, "game (copy 2).sav")]
    [InlineData("game", new[] { "game" }, "game (copy)")]
    public void ANewFileNeverTakesANameInUse(string name, string[] existing, string expected) =>
        Assert.Equal(expected, FileNames.Free(name, existing));
}
