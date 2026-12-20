using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Minimal Groq chat-completions client used only to turn a voice transcript
/// into a SearchIntent JSON object.
///
/// Why not Meta's LlmAgent/OpenAIProvider: that provider calls the Responses
/// API and returns the FIRST text item in the reply. With reasoning models
/// such as openai/gpt-oss-120b the first item is the model's reasoning, not
/// its answer, so the app sometimes parsed half-written JSON from the
/// reasoning ("Missing a closing quotation mark in string"). It also cannot
/// send Groq-specific options. This client asks Groq to leave the reasoning
/// out (include_reasoning=false) and to return valid JSON only
/// (response_format json_object), and reads choices[0].message.content.
///
/// Kept in our own Assets folder on purpose: edits inside
/// Library/PackageCache are overwritten whenever Unity refreshes packages.
/// </summary>
public static class GroqIntentClient
{
    private const string Endpoint = "https://api.groq.com/openai/v1/chat/completions";

    [Serializable] private class Message { public string role; public string content; }
    [Serializable] private class Choice { public Message message; public string finish_reason; }
    [Serializable] private class ChatResponse { public Choice[] choices; }

    /// <summary>
    /// Sends the system prompt and transcript and returns the model's JSON
    /// answer as a string. Throws on HTTP errors or an empty answer.
    /// </summary>
    public static async Task<string> GetIntentJsonAsync(
        string apiKey,
        string model,
        string reasoningEffort,
        string systemPrompt,
        string transcript,
        int timeoutSeconds = 20,
        CancellationToken cancellationToken = default(CancellationToken))
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Groq API key is missing. Add it in Settings.");
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Groq model name is missing.");

        string body = BuildBody(model, reasoningEffort, systemPrompt, transcript);

        using (var req = new UnityWebRequest(Endpoint, UnityWebRequest.kHttpVerbPOST))
        {
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Authorization", "Bearer " + apiKey);
            req.timeout = timeoutSeconds;

            UnityWebRequestAsyncOperation operation = req.SendWebRequest();
            while (!operation.isDone)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    req.Abort();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                await Task.Yield();
            }

            string responseText = req.downloadHandler?.text;

            if (req.result != UnityWebRequest.Result.Success)
            {
                throw new Exception(
                    $"Groq request failed ({req.responseCode}): {req.error}. " +
                    $"Response: {Truncate(responseText, 500)}");
            }

            ChatResponse parsed = JsonUtility.FromJson<ChatResponse>(responseText);
            Choice choice = parsed?.choices != null && parsed.choices.Length > 0 ? parsed.choices[0] : null;
            string content = choice?.message?.content;

            if (string.IsNullOrWhiteSpace(content))
            {
                throw new Exception(
                    $"Groq returned no answer (finish_reason={choice?.finish_reason ?? "<none>"}). " +
                    $"Response: {Truncate(responseText, 500)}");
            }

            return content;
        }
    }

    private static string BuildBody(string model, string reasoningEffort, string systemPrompt, string transcript)
    {
        var sb = new StringBuilder(2048);
        sb.Append("{\"model\":\"").Append(Escape(model)).Append('"');
        sb.Append(",\"messages\":[");
        sb.Append("{\"role\":\"system\",\"content\":\"").Append(Escape(systemPrompt)).Append("\"},");
        sb.Append("{\"role\":\"user\",\"content\":\"").Append(Escape(transcript)).Append("\"}");
        sb.Append(']');
        sb.Append(",\"temperature\":0");
        sb.Append(",\"include_reasoning\":false");
        if (!string.IsNullOrWhiteSpace(reasoningEffort))
            sb.Append(",\"reasoning_effort\":\"").Append(Escape(reasoningEffort)).Append('"');
        sb.Append(",\"response_format\":{\"type\":\"json_object\"}");
        sb.Append('}');
        return sb.ToString();
    }

    private static string Escape(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length + 16);
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string Truncate(string value, int max)
    {
        if (string.IsNullOrEmpty(value))
            return "<empty>";
        return value.Length <= max ? value : value.Substring(0, max) + "...";
    }
}
