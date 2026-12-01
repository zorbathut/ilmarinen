using Ilmarinen.TrayClient;
using NUnit.Framework;
using System.Net.Http;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Core.Tests;

/// <summary>How the tray takes a server that fails or answers with something it can't read: as a reading or an exception it reports, never one that ends it.</summary>
[TestFixture]
public class TrayApiTests
{
    private static readonly Uri Server = new("http://tray-test.invalid/");

    [Test]
    public async Task ReadWorker_AServerError_IsUnreachable_WithTheReason()
    {
        var api = Answering(HttpStatusCode.InternalServerError, "text/plain", "database down");

        var reading = await api.ReadWorkerAsync("w", CancellationToken.None);

        Assert.That(reading.Kind, Is.EqualTo(WorkerReadingKind.Unreachable));
        Assert.That(reading.Error, Does.Contain("database down"));
    }

    [TestCase("text/html", "<html>Please sign in</html>")]
    [TestCase("application/json", "{\"unexpected\": true}")]
    [TestCase("application/json", "null")]
    public async Task ReadWorker_AnAnswerItCantRead_IsUnreachable(string contentType, string body)
    {
        var api = Answering(HttpStatusCode.OK, contentType, body);

        var reading = await api.ReadWorkerAsync("w", CancellationToken.None);

        Assert.That(reading.Kind, Is.EqualTo(WorkerReadingKind.Unreachable));
        Assert.That(reading.Error, Is.Not.Empty);
    }

    [Test]
    public void Punt_AnAnswerItCantRead_IsARequestFailure()
    {
        var api = Answering(HttpStatusCode.Accepted, "text/html", "<html>Please sign in</html>");

        Assert.ThrowsAsync<HttpRequestException>(() => api.PuntAsync(new RunKey(Guid.NewGuid(), DateTime.UtcNow), force: false, CancellationToken.None));
    }

    private static TrayApi Answering(HttpStatusCode status, string contentType, string body)
    {
        return new TrayApi(new HttpClient(new Answer(status, contentType, body)), Server);
    }

    private class Answer : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _contentType;
        private readonly string _body;

        public Answer(HttpStatusCode status, string contentType, string body)
        {
            _status = status;
            _contentType = contentType;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, _contentType), RequestMessage = request });
        }
    }
}
