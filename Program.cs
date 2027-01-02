using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using Discord;
using Discord.WebSocket;
using FreneticUtilities.FreneticToolkit;
using FreneticUtilities.FreneticDataSyntax;
using FreneticUtilities.FreneticExtensions;
using System.Net.Http.Headers;
using Discord.Rest;
using System.Net;
using System.Runtime.Loader;
using ImageMagick;

namespace SimpleDiscordAIBot;

public static class ConfigHandler
{
    public static FDSSection Config = FDSUtility.ReadFile("config/config.fds");
}

public static class Util
{
    public static ByteArrayContent JSONContent(JObject jobj)
    {
        ByteArrayContent content = new(jobj.ToString(Formatting.None).EncodeUTF8());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public static JObject ParseToJson(this string input)
    {
        try
        {
            return JObject.Parse(input);
        }
        catch (JsonReaderException ex)
        {
            throw new JsonReaderException($"Failed to parse JSON `{input.Replace("\n", "  ")}`: {ex.Message}");
        }
    }

    /// <summary>Sends a JSON object post and receives a JSON object back.</summary>
    public static async Task<JObject> PostJson(this HttpClient client, string url, JObject data)
    {
        return (await (await client.PostAsync(url, JSONContent(data), Program.GlobalCancel.Token)).Content.ReadAsStringAsync()).ParseToJson();
    }
}

public record class LLMParams
{
    public int max_new_tokens = 1000;
    public int? max_think_tokens;
    public bool do_sample = true;
    public float temperature = 0.7f;
    public float top_p = 0.9f;
    public float typical_p = 1;
    public float min_p = 0.1f;
    public float repetition_penalty = 1.3f;
    public float encoder_repetition_penalty = 1.0f;
    public int repetition_penalty_range = 30;
    public int top_k = 0;
    public int min_length = 0;
    public int no_repeat_ngram_size = 0;
    public int num_beams = 1;
    public float penalty_alpha = 0;
    public int length_penalty = 1;
    public bool early_stopping = false;
    public int seed = -1;
    public bool add_bos_token = false;
    public bool skip_special_tokens = true;
    public bool ban_eos_token = false;
    public string[] stopping_strings = [];
    public string start_with;
}

public static class SwarmAPI
{
    public static HttpClient Client = new();

    public static string Session = "";

    public static string Address => ConfigHandler.Config.GetString("swarm_url");

    static SwarmAPI()
    {
        Client.DefaultRequestHeaders.Add("user-agent", "SimpleDiscordAIBot/1.0");
        Client.Timeout = TimeSpan.FromMinutes(ConfigHandler.Config.GetFloat("swarm_timeout", 2).Value);
    }

    public class SessionInvalidException : Exception
    {
    }

    public static async Task GetSession()
    {
        JObject sessData = await Client.PostJson($"{Address}/API/GetNewSession", []);
        Session = sessData["session_id"].ToString();
    }

    public static async Task<List<(byte[], string)>> SendRequest(string prompt)
    {
        string model = ConfigHandler.Config.GetString("swarm_model");
        return await RunWithSession(async () =>
        {
            JObject request = new()
            {
                ["images"] = ConfigHandler.Config.GetInt("images", 1),
                ["session_id"] = Session,
                ["donotsave"] = true,
                ["prompt"] = prompt,
                ["negativeprompt"] = ConfigHandler.Config.GetString("image_negative"),
                ["model"] = model,
                ["width"] = ConfigHandler.Config.GetInt("image_width"),
                ["height"] = ConfigHandler.Config.GetInt("image_height"),
                ["cfgscale"] = ConfigHandler.Config.GetDouble("image_cfg"),
                ["steps"] = ConfigHandler.Config.GetInt("image_steps"),
                ["seed"] = -1
            };
            if (ConfigHandler.Config.GetBool("use_aitemplate", false).Value)
            {
                request["enableaitemplate"] = true;
            }
            JObject generated;
            try
            {
                generated = await Client.PostJson($"{Address}/API/GenerateText2Image", request);
            }
            catch (JsonReaderException ex)
            {
                if (ex.Message.StartsWith("Failed to parse JSON ``:")) // It probably crashed and restarted.
                {
                    await Task.Delay(TimeSpan.FromMinutes(1.5));
                    generated = await Client.PostJson($"{Address}/API/GenerateText2Image", request);
                }
                else
                {
                    throw;
                }
            }
            if (generated.TryGetValue("error_id", out JToken errorId) && errorId.ToString() == "invalid_session_id")
            {
                throw new SessionInvalidException();
            }
            List<(byte[], string)> images = [.. generated["images"].Select(img =>
            {
                string type = img.ToString().After("data:").Before(";");
                //string ext = type == "image/gif" ? "gif" : (type == "video/webp" || type == "image/webp" ? "webp" : "jpg");
                string ext = type switch 
                {
                    "image/gif" => "gif",
                    "video/webp" or "image/webp" => "webp",
                    "image/png" => "png",
                    "video/mp4" => "mp4",
                    "video/webm" => "webm",
                    _ => "jpg"
                };
                Console.WriteLine($"Generated image of mime-type {type}, interpreting as {ext}");
                byte[] data = Convert.FromBase64String(img.ToString().After(";base64,"));
                return (data, ext);
            })];
            Console.WriteLine($"Generate {images.Count} images");
            if (images.Count == 0)
            {
                Console.WriteLine($"Raw response was: {generated}");
            }
            List<(byte[], string)> gifs = [.. images.Where(img => img.Item2 == "gif" || img.Item2 == "webp" || img.Item2 == "webm" || img.Item2 == "mp4")];
            if (gifs.Count == 1)
            {
                return gifs;
            }
            return images;
        });
    }

    public static async Task<T> RunWithSession<T>(Func<Task<T>> call)
    {
        if (string.IsNullOrWhiteSpace(Session))
        {
            await GetSession();
        }
        try
        {
            return await call();
        }
        catch (SessionInvalidException)
        {
            await GetSession();
            return await call();
        }
    }
}

public static class TextGenAPI
{
    public static HttpClient Client = new();

    static TextGenAPI()
    {
        Client.DefaultRequestHeaders.Add("user-agent", "SimpleDiscordAIBot/1.0");
        Client.Timeout = TimeSpan.FromMinutes(ConfigHandler.Config.GetFloat("textgen_timeout", 2).Value);
    }

    public static async Task<(string, string[])> IdentifyCurrentModel()
    {
        Console.WriteLine("Will try to identify current model");
        string data = await Client.GetStringAsync($"{ConfigHandler.Config.GetString("textgen_url")}/v1/internal/model/info");
        JObject parsed = data.ParseToJson();
        string modelName = parsed["model_name"].ToString();
        string[] loras = [.. parsed["lora_names"].Select(l => l.ToString())];
        Console.WriteLine($"Identified model: {modelName}, loras = [{string.Join(", ", loras)}]");
        return (modelName, loras);
    }

    public static async Task UnloadModel()
    {
        Console.WriteLine("will send unload model");
        await Client.PostAsync($"{ConfigHandler.Config.GetString("textgen_url")}/v1/internal/model/unload", new StringContent("{}"), Program.GlobalCancel.Token);
        await Task.Delay(TimeSpan.FromSeconds(1));
    }

    public static async Task LoadModel(string name, string[] loras)
    {
        JObject jData = new()
        {
            ["model_name"] = name
        };
        JObject loraData = new()
        {
            ["lora_names"] = new JArray(loras)
        };
        string serialized = JsonConvert.SerializeObject(jData);
        string loraSerialized = JsonConvert.SerializeObject(loraData);
        Console.WriteLine($"will send load model: {serialized}, loras = {loraSerialized}");
        await Client.PostAsync($"{ConfigHandler.Config.GetString("textgen_url")}/v1/internal/model/load", new StringContent(serialized, StringConversionHelper.UTF8Encoding, "application/json"), Program.GlobalCancel.Token);
        if (loras.Length > 0)
        {
            await Client.PostAsync($"{ConfigHandler.Config.GetString("textgen_url")}/v1/internal/lora/load", new StringContent(loraSerialized, StringConversionHelper.UTF8Encoding, "application/json"), Program.GlobalCancel.Token);
        }
    }

    public static string LastModel = null;

    public static string[] LastLoras = null;

    public static volatile bool IsUnloaded = false;

    public static volatile bool IsGenerating = false;

    public static async Task TempUnload()
    {
        if (IsUnloaded)
        {
            return;
        }
        IsUnloaded = true;
        (LastModel, LastLoras) = await IdentifyCurrentModel();
        await UnloadModel();
    }

    public static async Task ReloadIfUnloaded()
    {
        if (!IsUnloaded)
        {
            return;
        }
        await LoadModel(LastModel, LastLoras);
        IsUnloaded = false;
    }

    public static async Task<string> SendRequest(string prompt, string negativePrompt, LLMParams llmParam)
    {
        string startWith = llmParam.start_with ?? ConfigHandler.Config.GetString("start_with", null);
        if (startWith is not null)
        {
            if (llmParam.max_think_tokens >= 0 && startWith.TrimEnd().EndsWith("<think>"))
            {
                startWith = startWith.TrimEnd()[..^"<think>".Length];
            }
            prompt += startWith;
        }
        JObject jData = new()
        {
            ["prompt"] = prompt,
            ["max_tokens"] = llmParam.max_new_tokens,
            ["do_sample"] = llmParam.do_sample,
            ["temperature"] = llmParam.temperature,
            ["top_p"] = llmParam.top_p,
            ["min_p"] = llmParam.min_p,
            ["typical_p"] = llmParam.typical_p,
            ["repetition_penalty"] = llmParam.repetition_penalty,
            ["repetition_penalty_range"] = llmParam.repetition_penalty_range,
            ["encoder_repetition_penalty"] = llmParam.encoder_repetition_penalty,
            ["top_k"] = llmParam.top_k,
            ["min_length"] = llmParam.min_length,
            ["no_repeat_ngram_size"] = llmParam.no_repeat_ngram_size,
            ["num_beams"] = llmParam.num_beams,
            ["penalty_alpha"] = llmParam.penalty_alpha,
            ["length_penalty"] = llmParam.length_penalty,
            ["early_stopping"] = llmParam.early_stopping,
            ["seed"] = llmParam.seed,
            ["add_bos_token"] = llmParam.add_bos_token,
            ["ban_eos_token"] = llmParam.ban_eos_token,
            ["skip_special_tokens"] = llmParam.skip_special_tokens,
            ["custom_stopping_strings"] = JArray.FromObject(llmParam.stopping_strings),
            ["stop"] = JArray.FromObject(llmParam.stopping_strings)
        };
        if (negativePrompt is not null)
        {
            jData["negative_prompt"] = negativePrompt;
        }
        FDSSection otherParams = ConfigHandler.Config.GetSection("textgen_params");
        if (otherParams is not null)
        {
            foreach (string key in otherParams.GetRootKeys())
            {
                FDSData val = otherParams.GetRootData(key);
                jData[key] = val.Internal switch
                {
                    string str => str,
                    int i => i,
                    long l => l,
                    float f => f,
                    double d => d,
                    bool b => b,
                    _ => throw new Exception($"Unknown type {val.Internal.GetType()} for {key}")
                };
            }
        }
        if (llmParam.max_think_tokens >= 0)
        {
            jData["reasoning_budget_tokens"] = llmParam.max_think_tokens.Value;
            jData["reasoning_budget_start_tag"] = "<think>";
            jData["reasoning_budget_end_tag"] = "</think>";
            jData["reasoning_budget_message"] = "";
            jData["preserved_tokens"] = new JArray("<think>", "</think>");
        }
        string serialized = JsonConvert.SerializeObject(jData);
        Console.WriteLine($"will send: {serialized}");
        IsGenerating = true;
        try
        {
            while (IsUnloaded)
            {
                await Task.Delay(TimeSpan.FromSeconds(0.5), Program.GlobalCancel.Token);
            }
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(Program.GlobalCancel.Token);
            timeout.CancelAfter(Client.Timeout);
            using StringContent content = new(serialized, StringConversionHelper.UTF8Encoding, "application/json");
            JObject parsed;
            while (true)
            {
                using HttpResponseMessage response = await Client.PostAsync($"{ConfigHandler.Config.GetString("textgen_url")}/v1/completions", content, timeout.Token);
                string responseText = await response.Content.ReadAsStringAsync(timeout.Token);
                Console.WriteLine($"Response {(int)response.StatusCode} {response.StatusCode} text: {responseText}");
                parsed = JObject.Parse(responseText);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable || (string)parsed["error"]?["message"] != "Loading model")
                {
                    response.EnsureSuccessStatusCode();
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
            }
            string result = parsed["choices"][0]["text"].ToString().Trim();
            if (result.StartsWith("<think>"))
            {
                int endThink = result.IndexOf("</think>");
                if (endThink > 0)
                {
                    result = result[(endThink + "</think>".Length)..].Trim();
                }
            }
            return result;
        }
        finally
        {
            IsGenerating = false;
        }
    }
}

public static class WebhookServer
{
    public static string Listen;

    public static int Port;

    public static HttpListener Listener;

    public static void Init()
    {
        string listenStr = ConfigHandler.Config.GetString("web_listen", "none");
        string portStr = ConfigHandler.Config.GetString("web_port", "none");
        Console.WriteLine($"Webhook server configured as {listenStr}:{portStr}");
        if (listenStr.ToLowerFast() == "none" || string.IsNullOrWhiteSpace(listenStr) || portStr.ToLowerFast() == "none" || string.IsNullOrWhiteSpace(portStr))
        {
            Listen = null;
            Port = 0;
            return;
        }
        else
        {
            Listen = listenStr;
            Port = int.Parse(portStr);
        }
        Listener = new HttpListener();
        Listener.Prefixes.Add($"{listenStr}:{Port}/");
        Console.WriteLine("Starting web listener");
        Listener.Start();
        new Thread(Loop).Start();
    }

    public static void Loop()
    {
        while (!Program.GlobalCancel.IsCancellationRequested)
        {
            try
            {
                HttpListenerContext context = Listener.GetContext();
                string path = context.Request.Url.AbsolutePath;
                Console.WriteLine($"Got web request: {context.Request.HttpMethod} '{path}'");
                if (context.Request.HttpMethod != "POST")
                {
                    context.Response.StatusCode = 405;
                    context.Response.Close();
                    continue;
                }
                if (path == "/text_unload")
                {
                    try
                    {
                        TextGenAPI.TempUnload().Wait();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Error unloading: {ex}");
                    }
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                    continue;
                }
                if (path == "/text_reload")
                {
                    try
                    {
                        TextGenAPI.ReloadIfUnloaded().Wait();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Error reloading: {ex}");
                    }
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                    continue;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Webhook server error: {ex}");
            }
        }
    }
}

public static class Program
{
    public static DiscordSocketClient Client;

    public static AsciiMatcher AlphanumericMatcher = new(AsciiMatcher.BothCaseLetters + AsciiMatcher.Digits);

    public static CancellationTokenSource GlobalCancel = new();

    public record class CachedMessage(string Content, ulong RefId, ulong Author, string AuthorName);

    public static Dictionary<ulong, CachedMessage> MessageCache = [];

    public static async Task<CachedMessage> GetMessageCached(ulong channel, ulong id)
    {
        if (MessageCache.TryGetValue(id, out CachedMessage res))
        {
            return res;
        }
        IMessage message = await (Client.GetChannel(channel) as SocketTextChannel).GetMessageAsync(id);
        Console.WriteLine($"Must fill cache on message {message.Id}");
        if (message is null)
        {
            MessageCache[id] = null;
            return null;
        }
        string content = message.Content;
        if (message.Embeds is not null && message.Embeds.Count == 1 && !string.IsNullOrWhiteSpace(message.Embeds.First().Footer?.Text))
        {
            content = message.Embeds.First().Footer.Value.Text;
        }
        CachedMessage cache = new(content, message.Reference?.MessageId.GetValueOrDefault(0) ?? 0, message.Author?.Id ?? 0, message.Author?.Username ?? "");
        MessageCache[id] = cache;
        return cache;
    }

    public record struct MessageHolder(bool IsBot, string Name, string Text);

    public static void Shutdown()
    {
        GlobalCancel.Cancel();
        WebhookServer.Listener?.Stop();
    }

    public static void Main()
    {
        SpecialTools.Internationalize();
        Console.WriteLine("Starting...");
        AssemblyLoadContext.Default.Unloading += (_) => Shutdown();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
        DiscordSocketConfig config = new()
        {
            MessageCacheSize = 50,
            AlwaysDownloadUsers = true,
            GatewayIntents = GatewayIntents.AllUnprivileged | GatewayIntents.MessageContent
        };
        WebhookServer.Init();
        Client = new DiscordSocketClient(config);
        async Task onReady()
        {
            Console.WriteLine("Bot ready.");
            string statusType = ConfigHandler.Config.GetString("status_type", "none");
            if (statusType.ToLowerFast() != "none")
            {
                await Client.SetGameAsync(ConfigHandler.Config.GetString("status"), type: Enum.Parse<ActivityType>(statusType, true));
            }
        };
        Client.Ready += onReady;
        LLMParams llmParams = new()
        {
            stopping_strings = [.. ConfigHandler.Config.GetStringList("stopping_strings").Select(s => s.Replace("\\n", "\n"))],
            max_new_tokens = ConfigHandler.Config.GetInt("max_new_tokens", 1000).Value,
            max_think_tokens = ConfigHandler.Config.GetInt("max_think_tokens")
        };
        Client.MessageReceived += async (message) =>
        {
            try
            {
                if (message.Content is null || message.Author.IsBot || message.Author.IsWebhook || message is not IUserMessage userMessage || message.Channel is not IGuildChannel guildChannel)
                {
                    return;
                }
                string rawUser = AlphanumericMatcher.TrimToMatches(message.Author.Username);
                string prefix = ConfigHandler.Config.GetString("prefix");
                string user = prefix + ConfigHandler.Config.GetString("user_name_default");
                string botName = prefix + ConfigHandler.Config.GetString("bot_name");
                bool isSelfRef = message.Content.Contains($"<@{Client.CurrentUser.Id}>") || message.Content.Contains($"<@!{Client.CurrentUser.Id}>");
                List<MessageHolder> priors = [];
                if (message.Reference is not null && message.Reference.ChannelId == message.Channel.Id)
                {
                    CachedMessage cache = await GetMessageCached(message.Channel.Id, message.Reference.MessageId.Value);
                    if (cache is null)
                    {
                        return;
                    }
                    CachedMessage refMessage = await GetMessageCached(message.Channel.Id, message.Reference.MessageId.Value);
                    int count = 0;
                    while (refMessage is not null)
                    {
                        if (count++ > 20)
                        {
                            break;
                        }
                        isSelfRef = true;
                        if (refMessage.Author != Client.CurrentUser.Id || refMessage.RefId == 0)
                        {
                            return;
                        }
                        CachedMessage ref2 = await GetMessageCached(message.Channel.Id, refMessage.RefId);
                        if (ref2 is null)
                        {
                            return;
                        }
                        string aname = AlphanumericMatcher.TrimToMatches(ref2.AuthorName);
                        string msgRef = ref2.Content.Replace($"<@{Client.CurrentUser.Id}>", "").Replace($"<@!{Client.CurrentUser.Id}>", "").Trim();
                        priors.Add(new(true, botName, refMessage.Content));
                        priors.Add(new(false, aname, msgRef));
                        refMessage = ref2.RefId == 0 ? null : await GetMessageCached(message.Channel.Id, ref2.RefId);
                    }
                }
                if (!isSelfRef)
                {
                    return;
                }
                string userSplit = ConfigHandler.Config.GetString("user_split", ": ");
                string botSplit = ConfigHandler.Config.GetString("bot_split", ":");
                string messageEnd = ConfigHandler.Config.GetString("message_end", "\n");
                string historyUserFormat = ConfigHandler.Config.GetString("history_user_format", "{{name}}{{user_split}}{{message}}");
                string FormatHistoryMessage(MessageHolder m)
                {
                    if (m.IsBot)
                    {
                        return $"{m.Name}{userSplit}{m.Text}{messageEnd}";
                    }
                    string name = m.Name.Length < 3 ? user : prefix + m.Name;
                    return FillPromptTags(historyUserFormat, m.Name).Replace("{{name}}", name).Replace("{{user_split}}", userSplit).Replace("{{message}}", m.Text) + messageEnd;
                }
                string[] history = [.. priors.Select(FormatHistoryMessage).Reverse()];
                string prior = history.JoinString("");
                string input = message.Content.Replace($"<@{Client.CurrentUser.Id}>", "").Replace($"<@!{Client.CurrentUser.Id}>", "").Trim();
                Console.WriteLine($"Got input: {prior} {input}");
                bool doImage = false;
                string imagePrompt = null;
                string imagePromptReplaceMe = "{prompt}";
                string prePrompt = "";
                string negativePrompt = null;
                string FillPromptTags(string prompt, string username = null)
                {
                    return prompt.Replace("{{user}}", user).Replace("{{username}}", username ?? rawUser).Replace("{{char}}", botName).Replace("{{bot}}", botName).Replace("{{date}}", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm"));
                }
                if (input.StartsWith("[nopreprompt]"))
                {
                    input = input["[nopreprompt]".Length..].Trim();
                }
                else
                {
                    input = input.Replace("\n", " ");
                    string promptType = "preprompt";
                    FDSSection imagePrefixSection = ConfigHandler.Config.GetSection("prefixes");
                    if (imagePrefixSection is not null)
                    {
                        foreach (string imgPrefix in imagePrefixSection.GetRootKeys())
                        {
                            if (input.StartsWith(imgPrefix))
                            {
                                imagePrompt = imagePrefixSection.GetString(imgPrefix);
                                doImage = true;
                                promptType = "image_preprompt";
                                imagePromptReplaceMe = "{llm_prompt}";
                                input = input[imgPrefix.Length..].Trim();
                                break;
                            }
                        }
                    }
                    if (!doImage && input.StartsWith("[text]"))
                    {
                        input = input["[text]".Length..].Trim();
                    }
                    else if (!doImage)
                    {
                        string isImagePrompt = ConfigHandler.Config.GetString($"guilds.{guildChannel.GuildId}.is_image_prompt");
                        if (isImagePrompt is not null)
                        {
                            string isImagePromptText = FillPromptTags(ConfigHandler.Config.GetStringList($"pre_prompts.{isImagePrompt}").JoinString("\n") + "\n");
                            string priorShort = history.TakeLast(2).JoinString("");
                            LLMParams paramsToUse = llmParams with { max_new_tokens = 10, max_think_tokens = null, repetition_penalty = 1, start_with = ConfigHandler.Config.GetString("is_image_prompt_start_with") };
                            string isImageAnswer = await TextGenAPI.SendRequest($"{isImagePromptText}{priorShort}{user}{userSplit}{input}{messageEnd}{botName}{botSplit}", null, paramsToUse);
                            Console.WriteLine($"Got is image answer for '{input}': {isImageAnswer}");
                            if (isImageAnswer.ToLowerFast().Trim().StartsWith("image"))
                            {
                                doImage = true;
                                promptType = "image_preprompt";
                                imagePrompt = ConfigHandler.Config.GetString("prefixes.[image]", "{llm_prompt}");
                                imagePromptReplaceMe = "{llm_prompt}";
                            }
                        }
                    }
                    if (imagePromptReplaceMe == "{llm_prompt}")
                    {
                        int llmPromptStart = imagePrompt.IndexOf("{llm_prompt:");
                        int llmPromptEnd = llmPromptStart == -1 ? -1 : imagePrompt.IndexOf('}', llmPromptStart);
                        if (llmPromptStart != -1 && llmPromptEnd != -1)
                        {
                            imagePromptReplaceMe = imagePrompt[llmPromptStart..(llmPromptEnd + 1)];
                            promptType = imagePrompt[(llmPromptStart + "{llm_prompt:".Length)..llmPromptEnd];
                            Console.WriteLine($"Special LLM preprompt request: {promptType} with tag {imagePromptReplaceMe} in image prompt");
                        }
                    }
                    prePrompt = ConfigHandler.Config.GetString($"guilds.{guildChannel.GuildId}.{promptType}");
                    if (prePrompt is null)
                    {
                        prePrompt = ConfigHandler.Config.GetString($"guilds.*.{promptType}");
                        if (prePrompt is null)
                        {
                            Console.WriteLine("Bad guild or bad preprompt label");
                            return;
                        }
                    }
                    prePrompt = FillPromptTags(ConfigHandler.Config.GetStringList($"pre_prompts.{prePrompt}").JoinString("\n") + "\n");
                    negativePrompt = ConfigHandler.Config.GetString($"guilds.{guildChannel.GuildId}.negative_{promptType}");
                    negativePrompt ??= ConfigHandler.Config.GetString($"guilds.*.negative_{promptType}");
                    string neg = ConfigHandler.Config.GetStringList($"pre_prompts.{negativePrompt}")?.JoinString("\n");
                    negativePrompt = neg is null ? "" : FillPromptTags(neg + "\n");
                }
                using (message.Channel.EnterTypingState())
                {
                    LLMParams paramsToUse = doImage ? llmParams with { max_new_tokens = ConfigHandler.Config.GetInt("max_image_tokens", llmParams.max_new_tokens).Value, max_think_tokens = ConfigHandler.Config.GetInt("max_image_think_tokens", llmParams.max_think_tokens) } : llmParams;
                    string currentTurn = $"{user}{userSplit}{input}{messageEnd}{botName}{botSplit}";
                    string res;
                    if (doImage && !imagePrompt.Contains(imagePromptReplaceMe))
                    {
                        res = input;
                    }
                    else
                    {
                        res = await TextGenAPI.SendRequest($"{prePrompt}{prior}{currentTurn}", $"{negativePrompt}{prior}{currentTurn}", paramsToUse);
                    }
                    int line = res.IndexOf("\n#");
                    if (line != -1)
                    {
                        res = res[..line];
                    }
                    res = res.Replace("\\", "\\\\").Replace("<", "\\<").Replace(">", "\\>").Replace("@", "\\@ ").Replace("[", "\\[").Replace("]", "\\]").Replace("http://", "").Replace("https://", "").Trim();
                    if (res.Length > 1900)
                    {
                        res = res[0..1900] + "...";
                    }
                    if (doImage && imagePrompt.Contains(imagePromptReplaceMe) && ConfigHandler.Config.GetInt("max_image_prompt_length") is int limit && limit > 0 && res.Length > limit)
                    {
                        res = res[..limit];
                    }
                    Console.WriteLine($"\n\n{currentTurn}{res}{messageEnd}\n");
                    if (string.IsNullOrWhiteSpace(res))
                    {
                        res = "[Error]";
                    }
                    if (!doImage)
                    {
                        await (message as IUserMessage).ReplyAsync(res, allowedMentions: AllowedMentions.None);
                        return;
                    }
                    EmbedBuilder embedded = new EmbedBuilder() { Description = "(Please wait, generating...)" }.WithFooter(res);
                    string actualPrompt = imagePrompt.Replace(imagePrompt.Contains(imagePromptReplaceMe) ? imagePromptReplaceMe : "{prompt}", res.Replace("<", "").Replace(':', '_'));
                    Console.WriteLine($"Generate image with prompt: {actualPrompt}");
                    IUserMessage botMessage = await (message as IUserMessage).ReplyAsync(embed: embedded.Build(), allowedMentions: AllowedMentions.None);
                    List<(byte[], string)> imgs = await SwarmAPI.SendRequest(actualPrompt);
                    string msgText = null;
                    List<FileAttachment> attachments = null;
                    async Task apply()
                    {
                        await botMessage.ModifyAsync(m =>
                        {
                            if (msgText is not null)
                            {
                                m.Content = msgText;
                            }
                            if (attachments is not null)
                            {
                                m.Attachments = Optional.Create<IEnumerable<FileAttachment>>(attachments);
                            }
                            m.Embed = embedded.Build();
                        });
                    }
                    if (imgs.Count == 0)
                    {
                        embedded.Description = "Failed to generate :(";
                        await apply();
                    }
                    else
                    {
                        if (imgs.Count > 1)
                        {
                            using MagickImageCollection images = new();
                            uint width = 0, height = 0;
                            foreach ((byte[] data, _) in imgs)
                            {
                                MagickImage image = new(data);
                                images.Add(image);
                                width = Math.Max(width, image.Width);
                                height = Math.Max(height, image.Height);
                            }
                            uint columns = (uint)Math.Ceiling(Math.Sqrt(images.Count));
                            uint rows = (uint)Math.Ceiling((double)images.Count / columns);
                            using MagickImage img = new(MagickColors.Transparent, width * columns, height * rows) { Quality = 75 };
                            for (int i = 0; i < images.Count; i++)
                            {
                                img.Composite(images[i], (int)(i % columns * width), (int)(i / columns * height), CompositeOperator.Over);
                            }
                            imgs = [(img.ToByteArray(MagickFormat.Jpeg), "jpg")];
                        }
                        embedded.Description = $"<@{message.Author.Id}>'s AI-generated image";
                        ulong logChan = ConfigHandler.Config.GetUlong("image_log_channel").Value;
                        using MemoryStream imgStream = new(imgs[0].Item1);
                        string fname = $"generated_img_for_{message.Author.Id}.{imgs[0].Item2}";
                        SocketTextChannel actualLogChan = Client.GetChannel(logChan) as SocketTextChannel;
                        if (imgs[0].Item2 == "webp" || imgs[0].Item2 == "webm" || imgs[0].Item2 == "mp4")
                        {
                            attachments = [];
                            attachments.Add(new FileAttachment(imgStream, fname));
                            await actualLogChan.SendMessageAsync(text: $"Video: {botMessage.GetJumpUrl()}");
                        }
                        else
                        {
                            RestUserMessage msg = await actualLogChan.SendFileAsync(imgStream, fname, text: botMessage.GetJumpUrl());
                            embedded.ImageUrl = msg.Attachments.First().Url;
                        }
                        await apply();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed: {ex}");
            }
        };
        Console.WriteLine("Logging in to Discord...");
        Client.LoginAsync(TokenType.Bot, ConfigHandler.Config.GetString("discord_token")).Wait();
        Console.WriteLine("Connecting to Discord...");
        Client.StartAsync().Wait();
        Console.WriteLine("Running Discord!");
        onReady().Wait();
        while (true)
        {
            string input = Console.ReadLine();
            if (input is null)
            {
                return;
            }
            input = input.Replace("\n", "   ");
            string fullPrompt = $"User: {input}\nBot: ";
            string res = TextGenAPI.SendRequest(fullPrompt, null, llmParams).Result;
            Console.WriteLine($"AI says back: {res}");
            int line = res.IndexOf('\n');
            if (line != -1)
            {
                res = res[..line];
            }
            Console.WriteLine($"\n\nUser: {input}\nBot: {res}\n\n");
        }
    }
}
