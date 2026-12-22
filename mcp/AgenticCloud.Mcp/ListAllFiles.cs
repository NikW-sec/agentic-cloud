using ModelContextProtocol.Server;
using System.ComponentModel;
using ModelContextProtocol;

public class AllFiles
{
      private static readonly HttpClient client = new HttpClient(); //object for http request to the backend endpoint
      [McpServerTool(Name = "ListAllFiles")] //define as mcp tool and give it a name
      [Description("List all the files stored on the cloud device")] //description for the agents

      public static async Task<string> ListAllFiles() //asyn Task to allow await
    {
        string json;
        try
        {
         using HttpResponseMessage jsonOutput = await client.GetAsync("http://localhost:5086/api/files");
         json = await jsonOutput.Content.ReadAsStringAsync(); //conver json to string
         if (!jsonOutput.IsSuccessStatusCode)
          {
              throw new McpException($"Backend returned HTTP {(int)jsonOutput.StatusCode}"); //mcp error shows the agent the direct error, generic throw new excpetion will mask the error and only tell the agent an error occured
          }
        }
        catch (HttpRequestException e)
        {
          Console.WriteLine(e);
          throw new McpException("Backend unreachable. Use GetHealth to verify");
        }
        return json;
    }



}