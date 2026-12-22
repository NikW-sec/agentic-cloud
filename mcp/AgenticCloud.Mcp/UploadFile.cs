using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;
using ModelContextProtocol;

public class Upload
{
    private static HttpClient client = new HttpClient();
    [McpServerTool(Name = "UploadFile")] //define as mcp tool and give it a name
    [Description("Upload any file type to cloud device.Ensure the fileName has its suffix.Please fill in the parameter isBase64, true if the content passing in is in base64 and false if content passin in is string, if content is in binary please encdoe it to base64 yourself, report to user if there is error")] //description for the agents
    
    // three parameters needed, Firs is the name of the file, then content which can be in string or base64, last parameter is for agent to decide if the content passing in is string or base64
    //the content is then converted to byte, method depend of third parameter
    //contnet must not be in binary format
    public static async Task<string> UploadFile(string fileName, string content, bool isBase64)
    {
        try
        {
            byte[] bytes;   //this stores the content in byte form as the backend requires content in byte form
            //backend require a single http request and in multipart format, need to pass in 3 parameters
            if (isBase64) // if the content is in base64
            {
                bytes = Convert.FromBase64String(content);
            }
            else
            {
                bytes = Encoding.UTF8.GetBytes(content);
            }
            using ByteArrayContent data = new ByteArrayContent(bytes); //format byte, "using" to release the resource once it is completed
            using MultipartFormDataContent form = new MultipartFormDataContent(); //backend uses multipart formatting

            form.Add(data,"file",fileName); // the second field is a constant that requires by the backend, because of multipart formatting? 

            using HttpResponseMessage response = await client.PostAsync("http://localhost:5086/api/files", form); //send the multipart formatted message to backend

            response.EnsureSuccessStatusCode(); //ensure the transmission to backend is sucessful, else throw exception

            return await response.Content.ReadAsStringAsync();
        }
        catch (FormatException) //catch if the base64 format is not correct
        {
            throw new McpException("Invalid base64 content");  //mcpException to let agents see it
        }
        catch (HttpRequestException ex)
        {
            throw new McpException($"Http request error:{ex}");
        }

        
    }
}