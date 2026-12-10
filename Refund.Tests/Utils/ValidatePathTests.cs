namespace Refund.Tests.Utils;

public sealed class ValidatePathTests
{
    [Fact]
    public void FileOpenedByAnotherReaderIsValid()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".mrc");
        File.WriteAllBytes(path, new byte[1024]);
        try
        {
            using var reader = File.OpenRead(path);

            Assert.Equal("", Helper.ValidatePath(path, ["*.mrc"]));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
