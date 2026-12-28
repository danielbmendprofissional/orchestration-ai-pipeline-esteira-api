using Esteira.Api.Autenticacao;
using Esteira.Api.Erros;
using Esteira.Api.Middleware;
using Esteira.Api.Paginacao;
using Esteira.Api.Pipeline;
using Esteira.Api.Seguranca;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Data.Common.Persistence;
using Esteira.IoC;
using Esteira.IoC.Configuracoes;
using Esteira.Messaging;
using Esteira.Messaging.Consumers;
using MassTransit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Newtonsoft.Json.Serialization;
using Prometheus;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Sinks.OpenTelemetry;

var builder = WebApplication.CreateBuilder(args);

// O logger fica no host, não no Log.Logger estático: cada host (inclusive os de teste, em paralelo) escreve nos próprios sinks.
builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext();

    // Rodando fora do Docker, o log vai pro Loki via OTLP (docs/agents/observabilidade-backup.md).
    var otlpEndpoint = context.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
    if (!string.IsNullOrWhiteSpace(otlpEndpoint))
    {
        configuration.WriteTo.OpenTelemetry(otlp =>
        {
            otlp.Endpoint = otlpEndpoint;
            otlp.Protocol = context.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"] == "grpc"
                ? OtlpProtocol.Grpc
                : OtlpProtocol.HttpProtobuf;
            otlp.ResourceAttributes = Configuracao.AtributosOtel(context.Configuration["OTEL_RESOURCE_ATTRIBUTES"]);
            otlp.ResourceAttributes["service.name"] = "esteira-api";
        });
    }
}, preserveStaticLogger: true);

builder.Services
    .AddControllers(options =>
    {
        options.Filters.Add<ResultadoFilter>();
    })
    .ConfigureApiBehaviorOptions(options =>
    {
        // Corpo ilegível ou com tipo errado sai no mesmo formato de erro da ADR-0003.
        options.InvalidModelStateResponseFactory = RequisicaoInvalida.Resposta;
    })
    .AddNewtonsoftJson(opt =>
    {
        opt.SerializerSettings.NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore;
        // Newtonsoft não conhece DateOnly: data pura sai e entra como "yyyy-MM-dd" (validade da Exceção, E2b).
        opt.SerializerSettings.Converters.Add(new Esteira.Api.Serializacao.DateOnlyJsonConverter());
        opt.SerializerSettings.ContractResolver = new Esteira.Api.Serializacao.ContratoComNulosResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy { OverrideSpecifiedNames = false }
        };
    });

// Migrations (dotnet ef) usam o owner do banco; a API em runtime, só a role de aplicação.
var connectionString = Configuracao.Obrigatoria(
    builder.Configuration,
    EF.IsDesignTime ? "ConnectionStrings:PostgresMigrations" : "ConnectionStrings:Postgres");

builder.Services.AddDbContext<EsteiraContext>(options => options.UsarPostgres(connectionString));
builder.Services.AddDbContext<EsteiraReadContext>(options => options.UsarPostgres(connectionString));

// Exception não tratada: Problem Details 500 com traceId, sem detalhe técnico (ADR-0003).
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ErroInesperadoHandler>();

// Dois documentos: `v1` (front, sessão) e `pipeline-v2` (pipeline, id_token); o GroupName do controller os separa (ADR-0013).
builder.Services.AddOpenApi(o => o.AddSchemaTransformer(Esteira.Api.OpenApi.TransformadorDoContratoDoFront.Aplicar));
// Rota sem grupo entra no `v1` (padrão do ASP.NET); o `pipeline-v2` só aceita o que declara o próprio grupo.
builder.Services.AddOpenApi(PipelineV2Controller.DocumentoOpenApi, o =>
{
    o.ShouldInclude = descricao => descricao.GroupName == PipelineV2Controller.DocumentoOpenApi;
    // O controller lê o corpo à mão (limite de tamanho, JSON ilegível = 422), então o ApiExplorer não o vê: publica o do resultado
    // (inclui os campos opcionais `notas`, E5.4, e `backup`, X4.1) para o template-ci e o front gerarem os tipos.
    o.AddOperationTransformer(async (operacao, contexto, ct) =>
    {
        if (contexto.Description.RelativePath != "api/pipeline/v2/resultado")
            return;
        var schema = await contexto.GetOrCreateSchemaAsync(typeof(PipelineV2Controller.CorpoDoResultado), null, ct);
        operacao.RequestBody = new Microsoft.OpenApi.OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, Microsoft.OpenApi.OpenApiMediaType> { ["application/json"] = new() { Schema = schema } }
        };
    });
});

var keycloakAuthority = Configuracao.Obrigatoria(builder.Configuration, "Keycloak:Authority");
builder.Services.Configure<AutenticacaoSettings>(builder.Configuration.GetSection(AutenticacaoSettings.Secao));
Configuracao.Obrigatoria(builder.Configuration, "Keycloak:ClientId");
Configuracao.Obrigatoria(builder.Configuration, "Keycloak:ClientSecret");
Configuracao.Obrigatoria(builder.Configuration, "Autenticacao:UrlPublica");
// Timeout bem abaixo do TTL da trava de refresh (10 s): a troca nunca sobrevive à própria trava.
builder.Services.AddHttpClient<IProvedorOidc, ProvedorOidcKeycloak>(cliente => cliente.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddScoped<FluxoLogin>();
builder.Services.AddScoped<FluxoSessao>();
// Sessão BFF (ADR-0004): cookie opaco -> sessão no Redis. Sem JWT Bearer.
builder.Services
    .AddAuthentication(SessaoAuthenticationHandler.Esquema)
    .AddScheme<AuthenticationSchemeOptions, SessaoAuthenticationHandler>(SessaoAuthenticationHandler.Esquema, null)
    // `id_token` do GitLab na superfície /api/pipeline/v2 (E1.3).
    .AddPipelineIdToken(builder.Configuration);
// Sessão exigida por padrão em todo endpoint; quem não quer declara [AllowAnonymous].
builder.Services.AddAuthorization(options =>
    options.FallbackPolicy = new AuthorizationPolicyBuilder(SessaoAuthenticationHandler.Esquema).RequireAuthenticatedUser().Build());
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IUsuarioAtual, UsuarioAtual>();

// Limite de requisições em /api/v1/auth/* (X5): Seguranca:LimiteDeAuthPorMinuto (padrão 30).
builder.Services.AddLimiteDeAuth(builder.Configuration);

builder.Services.AddSessaoRedis(builder.Configuration);
// Tempo real (T1.2): pub/sub no Redis + fan-out em memória para o SSE em /api/v1/eventos. Limites do stream: EventosOptions.
builder.Services.AddEventosDeTempoReal(builder.Configuration);
builder.Services.TryAddSingleton<Esteira.Api.Eventos.EventosOptions>();
builder.Services.AddSingleton<Esteira.Api.Eventos.ConexoesDeEventos>();
// Consumer da Ação do bot (P2b.2–P2b.4): executa abrir-review, aprovar e reprovar no GitLab, com retry das falhas transitórias.
builder.Services.AddMensageria(builder.Configuration, builder.Environment.IsProduction(),
    x =>
    {
        x.AddConsumer<AcaoBotPedidaConsumer, AcaoBotPedidaConsumerDefinition>();
        // Registro do hook do GitLab no Projeto (T1.4).
        x.AddConsumer<RegistrarWebhookPedidoConsumer>();
    });
// Partida do webhook (T1.4): enfileira o registro dos Projetos ativos sem hook.
builder.Services.AddHostedService<PartidaDoWebhookService>();
// Consulta periódica do status da pipeline do `abrir-review` (P2b.3): confirma/falha a Ação quando o preview termina.
builder.Services.AddHostedService<ConsultaDePipelinesService>();
// Reconciliação da produção (E4): libera a ocupação da prd que ficou para trás por Fluxo terminal (Orquestracao:IntervaloDaReconciliacaoSegundos).
builder.Services.AddHostedService<ReconciliacaoDaProducaoService>();
builder.Services.AddHostedService<LembreteDeLimpezaService>();
// Aviso por e-mail das Decisões (E3b.4): só age com Features:E3b (e E3, E3c, P1); cadência em Aviso:IntervaloMinutos (padrão 5).
builder.Services.AddHostedService<AvisoPorEmailService>();
// Leitor de divergência dos flags de produção (E7.5): só age com Features:E7; cadência em Flags:IntervaloDeLeituraMinutos (padrão 15).
builder.Services.AddHostedService<LeituraDeFlagsService>();
builder.Services.AddDependencyInjection();
// Métricas do trabalho parado (O1), no registry que o /metrics publica.
builder.Services.AddSingleton(Metrics.DefaultRegistry);
builder.Services.AddHostedService<ColetaDeMetricasService>();
builder.Services.AddGitLab(builder.Configuration);
builder.Services.AddEmail(builder.Configuration);
builder.Services.AddPainelDeFatias(builder.Configuration);

// RabbitMQ entra pelo health check que o próprio MassTransit registra.
builder.Services.AddHealthChecks()
    .AddDbContextCheck<EsteiraContext>("postgres")
    .AddUrlGroup(new Uri($"{keycloakAuthority.TrimEnd('/')}/.well-known/openid-configuration"), "keycloak");
// O resultado do /health vale por Seguranca:CacheDoHealthSegundos (padrão 10), com uma execução por vez (X5).
builder.Services.AddCacheDoHealth(builder.Configuration);

// O Ingress é o único que alcança o Service da API no cluster, então os X-Forwarded-* dele são confiáveis; por padrão o
// ASP.NET só aceitaria proxy em loopback e ignoraria o cabeçalho. Só esquema e IP: o host público vem de Autenticacao:UrlPublica.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontend", policy => policy
        .WithOrigins(builder.Configuration.GetSection("Cors:Origens").Get<string[]>() ?? new[] { "http://localhost:4200" })
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials()
        .WithExposedHeaders(HeadersPaginacao.Resposta));
});

var app = builder.Build();

// Atrás do Ingress o TLS termina no proxy: sem isto o pod enxerga sempre http e o IP do Ingress. Tem de ser o primeiro
// da pipeline (antes do log e do redirect para HTTPS).
if (!app.Environment.IsDevelopment())
    app.UseForwardedHeaders();

app.UseMiddleware<TempoRequisicaoMiddleware>();
app.UseSerilogRequestLogging();
app.UseHttpMetrics();
// /health e /metrics só para Seguranca:RedesPermitidas (X5). Antes do redirect: de fora é 404, não 307.
app.UseRedesPermitidas();

// O documento OpenAPI também existe no qa: é o roteiro do scan de API do ZAP no pipeline.
if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Qa"))
    app.MapOpenApi().AllowAnonymous();

if (app.Environment.IsDevelopment())
{
    app.UseCors("Frontend");
    app.MapScalarApiReference().AllowAnonymous();
}

// HSTS só fora de Development e só nas respostas HTTPS (o esquema é o do X-Forwarded-Proto).
if (!app.Environment.IsDevelopment())
    app.UseHsts();

// Em Development a API fica atrás do proxy do ng serve (mesma origem do BFF, ADR-0004): redirecionar para HTTPS
// jogaria o login para outra origem (perfil "https" do launchSettings, porta 7239). Fora dele vale o redirect.
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();

app.UseExceptionHandler();

// Depois do UseForwardedHeaders (partição pelo IP do cliente) e antes da autenticação: recusa sem consultar sessão.
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
// Vivo (O1): nenhuma verificação, só diz que o processo atende. Pronto: as mesmas do /health, com o mesmo cache (X5).
app.MapHealthChecks("/health").AllowAnonymous().WithMetadata(new SoRedesPermitidas());
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous().WithMetadata(new SoRedesPermitidas());
app.MapHealthChecks("/health/ready").AllowAnonymous().WithMetadata(new SoRedesPermitidas());
app.MapMetrics(opcoes => opcoes.Registry = app.Services.GetRequiredService<CollectorRegistry>()).AllowAnonymous().WithMetadata(new SoRedesPermitidas());

await app.RunAsync();
