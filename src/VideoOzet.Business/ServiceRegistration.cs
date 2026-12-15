using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using System.Reflection;
using FluentValidation;
using MassTransit;
using Minio;
using VideoOzet.Business.Interfaces;
using VideoOzet.Business.Services;
using VideoOzet.Business.Infrastructure.Storage;

namespace VideoOzet.Business;

public static class ServiceRegistration
{
    public static IServiceCollection AddBusinessLayer(this IServiceCollection services, IConfiguration configuration, Action<IBusRegistrationConfigurator>? configureMassTransit = null)
    {
        services.AddAutoMapper(cfg => cfg.AddMaps(Assembly.GetExecutingAssembly()));
        
        services.AddValidatorsFromAssembly(Assembly.GetExecutingAssembly());

        bool isStandalone = configuration.GetValue<bool>("StandaloneMode");

        if (isStandalone)
        {
            services.AddScoped<IFileStorageService, LocalFileStorageService>();
        }
        else
        {
            // Minio Registration
            services.AddMinio(configureClient => configureClient
                .WithEndpoint(configuration["Minio:Endpoint"])
                .WithCredentials(configuration["Minio:AccessKey"], configuration["Minio:SecretKey"])
                .WithSSL(configuration.GetValue<bool>("Minio:UseSSL"))
                .Build());

            services.AddScoped<IFileStorageService, MinioFileService>();
        }

        // Services Registration
        services.AddScoped<IEgitimService, EgitimManager>();
        services.AddScoped<IVideoService, VideoManager>();
        services.AddScoped<IDokumanService, DokumanService>();
        services.AddScoped<IAudioExtractor, VideoOzet.Business.Infrastructure.Media.FfmpegAudioExtractor>();
        services.AddScoped<IRemoteMediaService, VideoOzet.Business.Infrastructure.Media.YtDlpMediaService>();
        services.AddSingleton<ITranscriptQualityEvaluator, TranscriptQualityEvaluator>();
        services.AddScoped<IYouTubeSearchService, YouTubeSearchService>();
        services.AddScoped<IGeminiProvider, VideoOzet.Business.Infrastructure.AI.GeminiSummarizer>();
        services.AddScoped<ITextChunker, VideoOzet.Business.Infrastructure.AI.TextChunker>();
        services.AddScoped<IContextualTextChunker, VideoOzet.Business.Infrastructure.AI.ContextualTextChunker>();
        services.AddScoped<IQueryDecomposer, QueryDecomposer>();
        services.AddScoped<IDeterministicClaimScanner, DeterministicClaimScanner>();
        services.AddHttpClient<VideoOzet.Business.Infrastructure.AI.GroqWhisperSttProvider>(client =>
        {
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        services.AddHttpClient<VideoOzet.Business.Infrastructure.AI.LocalFasterWhisperSttProvider>(client =>
        {
            client.Timeout = TimeSpan.FromHours(2);
        });
        services.AddHttpClient<VideoOzet.Business.Infrastructure.AI.GeminiAudioSttProvider>(client =>
        {
            client.Timeout = TimeSpan.FromMinutes(10);
        });

        var openAiKey = configuration["OPENAI_API_KEY"] ?? configuration["OpenAI:ApiKey"];
        if (!string.IsNullOrWhiteSpace(openAiKey))
        {
            services.AddHttpClient<ISttProvider, VideoOzet.Business.Infrastructure.AI.OpenAIWhisperProvider>(client =>
            {
                client.Timeout = TimeSpan.FromMinutes(10);
            });
            services.AddScoped<IEmbeddingProvider, VideoOzet.Business.Infrastructure.AI.OpenAIEmbeddingProvider>();
        }
        else
        {
            services.AddScoped<ISttProvider, VideoOzet.Business.Infrastructure.AI.CompositeSttProvider>();
            services.AddHttpClient<IEmbeddingProvider, VideoOzet.Business.Infrastructure.AI.OllamaEmbeddingProvider>(client =>
            {
                client.Timeout = TimeSpan.FromMinutes(5);
            });
        }

        services.AddScoped<ISynthesisProvider, VideoOzet.Business.Infrastructure.AI.ClaudeSynthesisProvider>();
        services.AddScoped<ISourceTopicMapper, SourceTopicMapper>();
        services.AddScoped<ISourceContextBuilder, SourceContextBuilder>();
        services.AddScoped<IQualityCheckService, QualityCheckService>();
        services.AddScoped<IStudioQaService, StudioQaService>();
        services.AddScoped<IAcademicResearchService, AcademicResearchService>();
        services.AddScoped<IAiSourceScoutService, AiSourceScoutService>();
        services.AddScoped<IPlanningBriefAssistantService, PlanningBriefAssistantService>();
        services.AddScoped<ILogService, LogManager>();
        services.AddHttpClient();
        services.AddSingleton<IAiProviderSettingsService, AiProviderSettingsService>();
        services.AddSingleton<IPipelineStateTracker, PipelineStateTracker>();
        services.AddSingleton<ISeriesPlannerProgressTracker, SeriesPlannerProgressTracker>();
        services.AddSingleton<IEpisodeProgressTracker, EpisodeProgressTracker>();

        if (isStandalone)
        {
            services.AddSingleton<ICacheService, VideoOzet.Business.Infrastructure.Cache.MemoryCacheService>();
        }
        else
        {
            // Redis Registration
            var redisConn = configuration["Redis:ConnectionString"] ?? "localhost:6380";
            var redisOptions = StackExchange.Redis.ConfigurationOptions.Parse(redisConn);
            redisOptions.AbortOnConnectFail = false;
            services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(StackExchange.Redis.ConnectionMultiplexer.Connect(redisOptions));
            services.AddSingleton<ICacheService, VideoOzet.Business.Infrastructure.Cache.RedisCacheService>();
        }

        // MassTransit Registration (InMemory for Standalone Desktop, RabbitMQ for Distributed)
        services.AddMassTransit(x =>
        {
            configureMassTransit?.Invoke(x); // Allows Worker/API to add consumers

            if (isStandalone)
            {
                x.UsingInMemory((context, cfg) =>
                {
                    cfg.UseMessageRetry(r =>
                    {
                        r.Exponential(3, TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3));
                        r.Ignore<Microsoft.EntityFrameworkCore.DbUpdateException>();
                        r.Ignore<System.Text.Json.JsonException>();
                        r.Ignore<VideoOzet.Business.Exceptions.BusinessException>();
                    });
                    cfg.ConfigureEndpoints(context);
                });
            }
            else
            {
                x.UsingRabbitMq((context, cfg) =>
                {
                    var host = configuration["RabbitMQ:Host"] ?? "localhost";
                    var portStr = configuration["RabbitMQ:Port"];
                    ushort port = ushort.TryParse(portStr, out var p) ? p : (ushort)5673;

                    cfg.Host(host, port, "/", h =>
                    {
                        h.Username(configuration["RabbitMQ:Username"] ?? "guest");
                        h.Password(configuration["RabbitMQ:Password"] ?? "guest");
                    });

                    cfg.UseMessageRetry(r =>
                    {
                        r.Exponential(5, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(5));
                        r.Ignore<Microsoft.EntityFrameworkCore.DbUpdateException>();
                        r.Ignore<System.Text.Json.JsonException>();
                        r.Ignore<VideoOzet.Business.Exceptions.BusinessException>();
                    });
                    
                    cfg.ConfigureEndpoints(context);
                });
            }
        });

        return services;
    }
}
