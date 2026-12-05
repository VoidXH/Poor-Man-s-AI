using System.Diagnostics;
using System.Text.Json.Nodes;

using VoidX.WPF;

using PoorMansAI.Configuration;
using PoorMansAI.Engines.BaseClasses;
using PoorMansAI.Engines.Orchestration;
using PoorMansAI.Engines.Models;
using PoorMansAI.Engines.Utilities;
using PoorMansAI.Extensions;
using PoorMansAI.NewTech.ContextDocTree;

namespace PoorMansAI.Engines;

/// <summary>
/// LLM chatbot using llama.cpp's API.
/// </summary>
public partial class LlamaCpp : ChatEngine {
    /// <summary>
    /// Whether this engine's model runs on the GPU.
    /// </summary>
    public override bool GPU => settings.GPU;

    /// <summary>
    /// URL of the running llama.cpp instance.
    /// </summary>
    string Server => "http://localhost:" + settings.Port;

    /// <summary>
    /// How this instance is configured.
    /// </summary>
    readonly LlamaCppSettings settings;

    /// <summary>
    /// Properly packs reasoning/thinking blocks for network delivery.
    /// </summary>
    readonly ReasoningParser parser = new();

    /// <summary>
    /// Path of each selectable model.
    /// </summary>
    readonly Dictionary<string, LLModel> models;

    /// <summary>
    /// Handles context documents.
    /// </summary>
    readonly ContextDocFinder contextDocs = new();

    /// <summary>
    /// Running llama.cpp server.
    /// </summary>
    Watchdog runner;

    /// <summary>
    /// Can cancel generation.
    /// </summary>
    CancellationTokenSource canceller;

    /// <summary>
    /// Used model in the running <see cref="instance"/>.
    /// </summary>
    LLModel lastModel;

    /// <summary>
    /// LLM chatbot using llama.cpp's API, loading models from the root configuration file.
    /// </summary>
    public LlamaCpp(LlamaCppSettings settings) : this(settings, settings.GetConfiguredModels()) { }

    /// <summary>
    /// LLM chatbot using llama.cpp's API.
    /// </summary>
    /// <param name="settings">How this instance is configured</param>
    /// <param name="models">Each model with its key from the website</param>
    public LlamaCpp(LlamaCppSettings settings, Dictionary<string, LLModel> models) {
        this.settings = settings;
        this.models = models;
        lastModel = models.First().Value;
        runner = new(Launch);
    }

    /// <summary>
    /// Make the system ready to launch llama-server.exe.
    /// </summary>
    public static void Ready() {
        Process[] processes = Process.GetProcessesByName("llama-server");
        foreach (Process process in processes) {
            process.Kill();
            process.WaitForExit();
            Logger.Warning("A previously stuck llama-server instance was killed.");
        }
    }

    /// <inheritdoc/>
    public override string Generate(Command command) {
        int split = command.Prompt.IndexOf('|');
        if (!models.TryGetValue(command.Prompt[..split], out LLModel model)) {
            Logger.Error("Model not found: " + command.Prompt[..split]);
            return ModelNotFound;
        }

        int timeout = settings.Timeout;
        if (lastModel.FilePath != model.FilePath) {
            lastModel = model;
            timeout += settings.Loading;
            runner.Dispose();
            runner = new(Launch);
        }

        string systemMessage = model.SystemMessage.Replace("{DATE}", DateTime.Now.ToString("yyyy-MM-dd"));
        JsonArray messages = [];
        messages.Add(new JsonObject {
            ["role"] = "system",
            ["content"] = Config.augmentWithSystemPrompt ? systemMessage : contextDocs.TransformPrompt(systemMessage)
        });

        string[] chat = command.Prompt[(split + 1)..].Split('|');
        if (model.PostMessage != null) {
            chat[^1] += model.PostMessage;
        }

        for (int i = 0, last = chat.Length - 1; i <= last; i++) {
            bool user = i % 2 == 0;
            string message = chat[i].Replace("&vert;", "|").Replace("\"", "\\\"");
            if (user && (!Config.augmentLatestOnly || i == last)) {
                message = contextDocs.TransformPrompt(message, Config.augmentWithSystemPrompt ? systemMessage : null);
            }
            messages.Add(new JsonObject {
                ["role"] = user ? "user" : "assistant",
                ["content"] = message
            });
        }

        JsonObject root = new() {
            ["model"] = "gpt-3.5-turbo",
            ["max_tokens"] = settings.Predict,
            ["messages"] = messages,
            ["n_discard"] = settings.Discard,
            ["temperature"] = model.Temperature,
            ["min_p"] = model.MinP,
            ["presence_penalty"] = model.PresencePenalty,
            ["reasoning_effort"] = model.Reasoning ? Config.chatReasoningEffort : "off",
            ["stream"] = true
        };
        model.Jinja?.Attach(root);
        if (!model.Reasoning) {
            root["chat_template_kwargs"] = new JsonObject {
                ["enable_thinking"] = false
            };
        }

        canceller = new();
        canceller.CancelAfter(timeout * 1000);
        string result;
        try {
            string endpoint = Server + "/v1/chat/completions";
            string authToken = null;
            if (Config.chatApiKeys != null && Config.chatApiKeys.Length > 0 &&
                !string.IsNullOrWhiteSpace(Config.chatApiKeys[0])) {
                authToken = Config.chatApiKeys[0];
            }

            ChatPreprocessor.RunChatPreprocessActions(ref endpoint, ref authToken, messages, root);
            result = HTTP.POST(endpoint, root.ToJsonString(), authToken, x => UpdateProgress(command, .5f, x),
                Config.serverPollInterval / 3 /* final callback also limits */, Parse, canceller.Token, 3600 /* large enough, but not crash-causing */);
        } catch (Exception e) {
            Console.Error.WriteLine(e);
            result = null;
        }

        if (model.Jinja?.ToolSelected ?? false) {
            result = model.Jinja.LaunchTool(this, command, UpdateProgress);
        }

        canceller.Dispose();
        canceller = null;
        Extension.RunChatPostprocessActions(messages, ref result);
        return result;
    }

    /// <summary>
    /// Override the current generation's timeout if a prompt is being processed.
    /// </summary>
    public void OverrideTimeout(int newTimeoutSeconds) => canceller?.CancelAfter(newTimeoutSeconds * 1000);

    /// <summary>
    /// Parse a generation endpoint result.
    /// </summary>
    string Parse(string result) {
        if (result.Length == 0) {
            return string.Empty;
        }
        try {
            JsonNode choices = JsonNode.Parse(result[6..])["choices"];
            JsonNode delta = choices[0]["delta"];
            JsonNode toolCalls = delta["tool_calls"];
            if (toolCalls == null) {
                return parser.Process(delta);
            } else {
                lastModel.Jinja.ParseToolCalls(toolCalls);
                return string.Empty;
            }
        } catch {
            return string.Empty;
        }
    }

    /// <inheritdoc/>
    public override void StopGeneration() => canceller?.Cancel();

    /// <inheritdoc/>
    public override void Dispose() {
        runner.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Relaunch with the currently selected <see cref="lastModelPath"/>.
    /// </summary>
    Process Launch() {
        string workingDir = settings.GPU ? Config.llamaCppGPURoot : Config.llamaCppCPURoot;
        string[] subfolders = Directory.GetDirectories(workingDir);
        if (subfolders.Length == 1 && !Directory.GetFiles(workingDir).Any(x => !x.EndsWith(".DS_Store"))) {
            workingDir = subfolders[0];
        }
        string executable = Path.Combine(workingDir, OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");

        ProcessStartInfo info = ProcessUtils.CreateRedirectedStartInfo(executable, workingDir);
        info.Arguments = $"-m \"{lastModel.FilePath}\" --port {settings.Port} -c {settings.Context} -np {settings.Parallel} -fa on --keep {settings.Keep}" +
            $" --temp {Config.chatTemperature:0.00} --min-p {Config.chatMinP:0.00} --presence-penalty {Config.chatPresencePenalty:0.00}" +
            $" --cache-type-k {settings.KVQuantization} --cache-type-v {settings.KVQuantization}";
        if (lastModel.Reasoning) {
            info.Arguments += $" --reasoning-budget {Config.chatReasoningBudget} --reasoning-effort {Config.chatReasoningEffort}";
        }
        if (!string.IsNullOrEmpty(lastModel.MMProjPath)) {
            info.Arguments += $" --mmproj \"{lastModel.MMProjPath}\"";
        }
        if (settings.GPU) {
            info.Arguments += " -ngl 999";
        }
        if (settings.MTP > 1) {
            info.Arguments += $" --spec-type draft-mtp --spec-draft-n-max {settings.MTP}";
        }
        if (Config.chatLocalhost) {
            info.Arguments += " --host 0.0.0.0";
        }
        if (Config.chatFixes) {
            string templateFile = FindChatTemplateFile(lastModel.FilePath);
            if (templateFile != null) {
                info.Arguments += $" --chat-template-file \"{templateFile}\"";
            }
        }
        if (Config.chatApiKeys.Length > 0) {
            info.Arguments += $" --api-key {string.Join(',', Config.chatApiKeys)}";
        }

        Process instance = Process.Start(info);
        Logger.Debug("Llama.cpp launched with: " + info.Arguments);
        instance.ErrorDataReceived += SanitizeLog;
        instance.OutputDataReceived += SanitizeLog;
        instance.BeginErrorReadLine();
        instance.BeginOutputReadLine();

        DateTime lastWarning = DateTime.UtcNow;
        while (true) {
            if (HTTP.GET(Server + "/health")?.Contains("ok") ?? false) {
                return instance;
            }
            if (DateTime.UtcNow - lastWarning >= TimeSpan.FromSeconds(30)) {
                Logger.Warning("The llama-server process failed to initialize in 30 seconds. Waiting...");
                lastWarning = DateTime.UtcNow;
            }
            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// Error message produced when a model name could not be found in the configuration.
    /// </summary>
    public static string ModelNotFound => "Model not found.";

    /// <summary>
    /// Find a matching Jinja chat template fix file for the given model file path.
    /// </summary>
    /// <param name="modelFilePath">The full path to the model file.</param>
    /// <returns>The path to the matching .jinja file, or null if no match is found.</returns>
    static string FindChatTemplateFile(string modelFilePath) {
        string modelBaseName = Path.GetFileNameWithoutExtension(modelFilePath);
        string fixesDir = Path.Combine(Directory.GetCurrentDirectory(), "Configuration", "Fixes");
        if (!Directory.Exists(fixesDir)) {
            return null;
        }

        foreach (string file in Directory.GetFiles(fixesDir, "*.jinja")) {
            string fixBaseName = Path.GetFileNameWithoutExtension(file);
            if (modelBaseName.StartsWith(fixBaseName, StringComparison.OrdinalIgnoreCase)) {
                return Path.GetFullPath(file);
            }
        }
        return null;
    }
}
