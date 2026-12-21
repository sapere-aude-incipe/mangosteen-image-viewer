using System.Diagnostics;
using System.IO;

namespace Mangosteen.Tests.Core;

[TestClass]
public sealed class ErrorLogTests
{
    [TestMethod]
    public void WritesTimestampedLinesAndKeepsOnePreviousFile()
    {
        var directory = Directory.CreateTempSubdirectory("mangosteen-errorlog-").FullName;
        try
        {
            var path = Path.Combine(directory, "Diagnostics", "errors.log");
            using var log = new ErrorLog(path, maximumBytes: 60);
            Assert.IsFalse(File.Exists(path));

            log.WriteLine("first failure with enough text to pass the limit");
            StringAssert.Contains(File.ReadAllText(path), "first failure");
            StringAssert.StartsWith(File.ReadAllText(path), DateTime.Now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture));

            log.TraceEvent(new TraceEventCache(), "Mangosteen", TraceEventType.Warning, 0, "second failure");
            StringAssert.Contains(File.ReadAllText(path), "second failure");
            StringAssert.Contains(File.ReadAllText(log.PreviousPath), "first failure");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void UnwritableLogDoesNotThrow()
    {
        var directory = Directory.CreateTempSubdirectory("mangosteen-errorlog-").FullName;
        try
        {
            // The log's own path is a directory.
            using var log = new ErrorLog(directory);
            log.WriteLine("failure");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
