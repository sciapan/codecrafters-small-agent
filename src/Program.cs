using OpenAI;
using OpenAI.Chat;
using System.ClientModel;
using System.Diagnostics;
using System.Text.Json.Serialization;

var prompt = "";
const string systemPrompt = "You are a coding assistant. Use tools to read, write, and execute code.";
const int bashTimeoutMs = 30_000;

for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "-p" && i + 1 < args.Length)
    {
        prompt = args[i + 1];
        break;
    }
}

if (string.IsNullOrEmpty(prompt))
{
    throw new Exception("Prompt must not be empty");
}

var apiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
var baseUrl = Environment.GetEnvironmentVariable("OPENROUTER_BASE_URL") ?? "https://openrouter.ai/api/v1";

if (string.IsNullOrEmpty(apiKey))
{
    throw new Exception("OPENROUTER_API_KEY is not set");
}

var client = new ChatClient(
    model: "anthropic/claude-haiku-4.5",
    credential: new ApiKeyCredential(apiKey),
    options: new OpenAIClientOptions
    {
        Endpoint = new Uri(baseUrl)
    }
);

var readTool = ChatTool.CreateFunctionTool(
    functionName: "read",
    functionDescription: "Read and return the contents of a file",
    functionParameters: BinaryData.FromString("""
                                              {
                                                "type": "object",
                                                "properties" : {
                                                     "file_path" : {
                                                       "type" : "string",
                                                       "description" : "The path to the file to read"
                                                     }
                                                   },
                                                "required" : ["file_path"]
                                              }
                                              """));

var writeTool = ChatTool.CreateFunctionTool(
    functionName: "write",
    functionDescription: "Write content to a file",
    functionParameters: BinaryData.FromString("""
                                              {
                                                "type": "object",
                                                "required": ["file_path", "content"],
                                                "properties": {
                                                  "file_path": {
                                                    "type": "string",
                                                    "description": "The path of the file to write to"
                                                  },
                                                  "content": {
                                                    "type": "string",
                                                    "description": "The content to write to the file"
                                                  }
                                                }
                                              }
                                              """));

var bashTool = ChatTool.CreateFunctionTool(
    functionName: "bash",
    functionDescription: "Execute a shell command",
    functionParameters: BinaryData.FromString("""
                                              {
                                                "type": "object",
                                                "required": ["command"],
                                                "properties": {
                                                  "command": {
                                                    "type": "string",
                                                    "description": "The command to execute"
                                                  }
                                                }
                                              }
                                              """));

var chatHistory = new List<ChatMessage> { new SystemChatMessage(systemPrompt), new UserChatMessage(prompt) };
var chatOptions = new ChatCompletionOptions { Tools = { readTool, writeTool, bashTool } };
ChatCompletion response = client.CompleteChat(chatHistory, chatOptions);

// repeat till model requesting tools calls
while (response.ToolCalls.Count > 0)
{
    // record model tools requests
    var assistantResponse = response.Content.Count > 0
        ? new AssistantChatMessage(response.Content)
        : new AssistantChatMessage("");
    foreach (var toolCall in response.ToolCalls)
    {
        // record tool use
        assistantResponse.ToolCalls.Add(toolCall);
    }
    
    chatHistory.Add(assistantResponse);
    
    // execute tools & record results
    foreach (var toolCall in assistantResponse.ToolCalls)
    {
        try
        {
            var toolCallResult = ExecuteTool(toolCall);
            chatHistory.Add(toolCallResult);
        }
        catch (Exception e)
        {
            chatHistory.Add(new ToolChatMessage(toolCall.Id, $"Tool call failed with error message: {e.Message}"));
        }    
    }

    // continue the loop
    response = client.CompleteChat(chatHistory, chatOptions);
}

// print final model response
Console.Write(response.Content[0].Text);

return;

ToolChatMessage ExecuteTool(ChatToolCall toolCall)
{
    switch (toolCall.FunctionName)
    {
        case "read":
        {
            var readArguments = toolCall.FunctionArguments.ToObjectFromJson<ReadToolArgs>();
            if (readArguments is null)
            {
                throw new ArgumentException("Unable to parse read arguments");
            }

            var content = ExecuteReadTool(readArguments);
            return new ToolChatMessage(toolCallId: toolCall.Id, content);
        }
        case "write":
        {
            var writeArguments = toolCall.FunctionArguments.ToObjectFromJson<WriteToolArgs>();
            if (writeArguments is null)
            {
                throw new ArgumentException("Unable to parse write arguments");
            }
            
            ExecuteWriteTool(writeArguments);
            return new ToolChatMessage(toolCallId: toolCall.Id, "File written successfully");
        }
        case "bash":
        {
            var bashArguments = toolCall.FunctionArguments.ToObjectFromJson<BashToolArgs>();
            if (bashArguments is null)
            {
                throw new ArgumentException("Unable to parse bash arguments");
            }
            
            var bashToolResult = ExecuteBashTool(bashArguments);
            return new ToolChatMessage(toolCallId: toolCall.Id, bashToolResult);
        }
    }

    throw new ArgumentException(
        $"Attempted to use unknown tool: {toolCall.FunctionName}. Known tools: read, write, bash");
}

string ExecuteReadTool(ReadToolArgs readToolArgs)
{
    return File.ReadAllText(readToolArgs.FilePath);
}

void ExecuteWriteTool(WriteToolArgs writeToolArgs)
{
    File.WriteAllText(writeToolArgs.FilePath, writeToolArgs.Content);
}

string ExecuteBashTool(BashToolArgs bashToolArgs)
{
    var processStartInfo = new ProcessStartInfo
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        FileName = "bash",
    };
    
    processStartInfo.ArgumentList.Add("-c");
    processStartInfo.ArgumentList.Add(bashToolArgs.Command);

    using var process = Process.Start(processStartInfo);
    if (process is null)
    {
        return "Failed to execute bash command";
    }
    
    var stdout = process.StandardOutput.ReadToEnd();
    var stderr = process.StandardError.ReadToEnd();
    
    if (!process.WaitForExit(bashTimeoutMs))
    {
        process.Kill();
        return "Bash command timed out";
    }

    return $"Exit code: {process.ExitCode}\nStdout:\n{stdout}\nStderr:\n{stderr}";
}

internal record ReadToolArgs
{
    [JsonPropertyName("file_path")]
    public string FilePath { get; init; }
}

internal record WriteToolArgs
{
    [JsonPropertyName("file_path")]
    public string FilePath { get; init; }

    [JsonPropertyName("content")]
    public string Content { get; init; }
}

internal record BashToolArgs
{
    [JsonPropertyName("command")]
    public string Command { get; init; }
}