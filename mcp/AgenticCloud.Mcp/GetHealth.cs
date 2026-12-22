using ModelContextProtocol.Server;
using System.ComponentModel;


public class Health
{
    private static readonly HttpClient client = new HttpClient(); //object for http request to the backend endpoint
    //attributes
    [McpServerTool(Name = "GetHealth")] //define as mcp tool and give it a name
    [Description("Check if the cloud server and storage is avilable")] //description for the agents
    
    public static async Task<string> GetHealth() //asyn Task to allow await
    {
        string json;
        try
        {
         HttpResponseMessage jsonOutput = await client.GetAsync("http://localhost:5086/api/health");
         json = await jsonOutput.Content.ReadAsStringAsync(); //conver json to string
        }
        catch (Exception e) //to catch if backend is down 
        {
          json = """{"server": "unreachable", "storage": "unknown"}""";
          Console.WriteLine(e);
            
        }
        return json;
    }
}

