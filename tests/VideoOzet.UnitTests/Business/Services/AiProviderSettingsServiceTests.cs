using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using VideoOzet.Business.Interfaces;
using VideoOzet.Business.Services;
using Xunit;

namespace VideoOzet.UnitTests.Business.Services;

public class AiProviderSettingsServiceTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }

    private static AiProviderSettingsService CreateService(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHttpMessageHandler(responder);
        var client = new HttpClient(handler);

        var mockFactory = new Mock<IHttpClientFactory>();
        mockFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);

        var mockCache = new Mock<ICacheService>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var mockLogger = new Mock<ILogger<AiProviderSettingsService>>();

        return new AiProviderSettingsService(mockCache.Object, config, mockFactory.Object, mockLogger.Object);
    }

    [Fact]
    public async Task TestConnectionAsync_Antigravity_ShouldReturnTrue_WhenModelsAndChatCompletionsSucceed()
    {
        var svc = CreateService(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"gemini-4-hydrogen-medium\"}]}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"OK\"}}]}", Encoding.UTF8, "application/json")
            };
        });

        var result = await svc.TestConnectionAsync(new AiProviderSettingsDto
        {
            ActiveProvider = "antigravity",
            AntigravityProxyUrl = "http://localhost:8045/v1",
            AntigravityProxyKey = "sk-test",
            AntigravityProxyModel = "gemini-4-hydrogen-medium",
            AntigravityProxyVideoPlanModel = "gemini-4-hydrogen-medium"
        });

        result.Success.Should().BeTrue();
        result.Message.Should().Contain("gemini-4-hydrogen-medium").And.Contain("yanıt veriyor");
    }

    [Fact]
    public async Task TestConnectionAsync_Antigravity_ShouldReturnFalse_WhenModelsIs200ButChatCompletionsIs503()
    {
        var svc = CreateService(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"gemini-3.8-flash-tiered\"}]}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("Model overloaded", Encoding.UTF8, "text/plain")
            };
        });

        var result = await svc.TestConnectionAsync(new AiProviderSettingsDto
        {
            ActiveProvider = "antigravity",
            AntigravityProxyUrl = "http://localhost:8045/v1",
            AntigravityProxyKey = "sk-test",
            AntigravityProxyModel = "gemini-3.8-flash-tiered",
            AntigravityProxyVideoPlanModel = "gemini-3.8-flash-tiered"
        });

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("503").And.Contain("gemini-3.8-flash-tiered");
    }
}
