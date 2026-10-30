using System.Net;
using System.Net.Http;
using System.Text;

namespace MovieParadise.Sync.TestSupport;

/// <summary>A scripted server: each request takes the next answer (or throws), and is recorded.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<(Func<HttpRequestMessage, HttpResponseMessage> Answer, TaskCompletionSource<bool>? Arrived, Task? Release)> _answers = new();
    public readonly List<(HttpRequestMessage Request, string Body)> Seen = new();

    public FakeHandler Then(HttpStatusCode status, string json, params (string, string)[] headers)
    {
        _answers.Enqueue((_ => Response(status, json, headers), null, null));
        return this;
    }

    /// <summary>The next request is answered by <paramref name="answer"/> (an answer that depends on the request).</summary>
    public FakeHandler Then(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        _answers.Enqueue((answer, null, null));
        return this;
    }

    public FakeHandler ThenThrow()
    {
        _answers.Enqueue((_ => throw new HttpRequestException("connection reset"), null, null));
        return this;
    }

    /// <summary>The next request signals <paramref name="arrived"/>, waits for <paramref name="release"/>, then answers: an answer in flight.</summary>
    public FakeHandler ThenAfter(TaskCompletionSource<bool> arrived, Task release, HttpStatusCode status, string json)
    {
        _answers.Enqueue((_ => Response(status, json), arrived, release));
        return this;
    }

    public int Pending => _answers.Count;

    private static HttpResponseMessage Response(HttpStatusCode status, string json, params (string, string)[] headers)
    {
        var r = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        foreach (var (k, v) in headers)
        {
            if (!r.Headers.TryAddWithoutValidation(k, v))
            {
                r.Content.Headers.TryAddWithoutValidation(k, v);
            }
        }
        return r;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (Seen)
        {
            Seen.Add((request, body));
        }
        var (answer, arrived, release) = _answers.Dequeue();
        if (arrived != null)
        {
            arrived.TrySetResult(true);
            await release!;
        }
        return answer(request);
    }
}
