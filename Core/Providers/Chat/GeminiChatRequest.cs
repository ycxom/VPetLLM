using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VPetLLM.Core.Providers.Chat;

internal static class GeminiChatRequest
{
    // 只重发返回 503 的这一次 POST。成功响应交给调用方后，流读取和工具执行都不在重试范围内。
    internal static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string json,
        CancellationToken cancellationToken, bool streaming = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(client.Timeout);
        var completion = streaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;

        async Task<HttpResponseMessage> SendAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            return await client.SendAsync(request, completion, budget.Token).ConfigureAwait(false);
        }

        var response = await SendAsync().ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
            return response;

        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(1);
        // 服务端要求久等时交给渠道路由，避免提前重发或长时间阻塞聊天。
        if (delay > TimeSpan.FromSeconds(3))
            return response;

        response.Dispose();
        await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, budget.Token).ConfigureAwait(false);
        return await SendAsync().ConfigureAwait(false);
    }
}
