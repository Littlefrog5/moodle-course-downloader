using System.Text;
using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.Agent;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var service = new AgentService(new MoodleClient(), new AccountStore(), new CourseCatalogStore(), new CourseLibraryStore());
            if (args is ["doctor", "--json"])
            {
                Console.WriteLine(JsonSerializer.Serialize(service.Doctor()));
                return 0;
            }
            if (args is ["mcp"])
            {
                await AgentHost.RunAsync(service).ConfigureAwait(false);
                return 0;
            }
            Console.Error.WriteLine("Usage: MoodleCourseDownloader.Agent.exe mcp | doctor --json");
            return 2;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("XMUM Moodle Agent could not start. Check its local installation.");
            return 1;
        }
    }
}
