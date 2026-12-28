using Docker.DotNet.Models;
using Esteira.Application.Common.Events;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Common.Events;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(Esteira.Integration.Tests.Infraestrutura.InfraestruturaFixture))]

namespace Esteira.Integration.Tests.Infraestrutura
{
    // PostgreSQL, RabbitMQ e Redis reais, um trio por execução do assembly. O schema sai das
    // migrations de verdade (as mesmas que rodam no deploy), não de EnsureCreated.
    // O Redis tem o usuário `esteira` com a ACL da infra (ai-infra, users.acl): chaves e canais `esteira:*`, `+@all -@dangerous -scan`.
    public sealed class InfraestruturaFixture : IAsyncLifetime
    {
        public const string UsuarioRedis = "esteira";
        public const string SenhaRedis = "senha-de-teste";
        public const string PrefixoRedis = "esteira:";

        // Cada banco próprio (ComBancoProprioAsync) abre o seu pool: o limite padrão de 100 estourava e derrubava testes ao acaso.
        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").WithCommand("-c", "max_connections=500").WithCreateParameterModifier(SoNoLoopback).Build();
        private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-alpine").WithCreateParameterModifier(SoNoLoopback).Build();
        private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").WithCreateParameterModifier(SoNoLoopback).Build();

        // X8: no Windows com Docker Desktop (WSL2), porta publicada em 0.0.0.0 ganha também um ouvinte do wslrelay.exe em 127.0.0.1, que é quem
        // atende os testes e trava sob carga: aceita a conexão e não responde (timeouts de Npgsql e Redis em testes diferentes a cada execução).
        // Publicada só no loopback, quem atende é o próprio Docker. Fora do Windows (CI, com o Docker possivelmente remoto) nada muda.
        private static void SoNoLoopback(CreateContainerParameters parametros)
        {
            if (!OperatingSystem.IsWindows())
                return;
            foreach (var porta in parametros.HostConfig.PortBindings.Values.SelectMany(p => p))
                porta.HostIP = "127.0.0.1";
        }

        // Preenchido só na cópia com banco próprio (ComBancoProprioAsync).
        private string? _bancoProprio;

        public InfraestruturaFixture() { }

        private InfraestruturaFixture(InfraestruturaFixture origem, string bancoProprio)
            => (_postgres, _rabbitMq, _redis, _bancoProprio) = (origem._postgres, origem._rabbitMq, origem._redis, bancoProprio);

        public string ConnectionString => _bancoProprio ?? _postgres.GetConnectionString();

        // Mesmos containers, banco novo e migrado, para o teste que não pode dividir o banco: o delivery service do outbox de qualquer host
        // entrega e apaga as linhas de todos, e os varredores (leitor de flags, consultas periódicas) agem sobre as Ações de todos.
        // A cópia não é descartada: os containers são da fixture do assembly.
        public async Task<InfraestruturaFixture> ComBancoProprioAsync()
        {
            var banco = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = $"t{Guid.NewGuid():N}" };
            var copia = new InfraestruturaFixture(this, banco.ConnectionString);
            await copia.MigrarAsync();
            return copia;
        }

        // Conexão do projeto (usuário restrito pela ACL), a que a API usa.
        public string RedisConnectionString => $"{_redis.Hostname}:{_redis.GetMappedPublicPort(6379)},user={UsuarioRedis},password={SenhaRedis},abortConnect=false";

        // Conexão administrativa, só para os testes inspecionarem as chaves.
        public string RedisAdminConnectionString => $"{_redis.Hostname}:{_redis.GetMappedPublicPort(6379)},allowAdmin=true,abortConnect=false";

        public IDictionary<string, string?> Configuracao(string ambienteMensageria) => new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = ConnectionString,
            ["ConnectionStrings:Redis"] = RedisConnectionString,
            ["Redis:KeyPrefix"] = PrefixoRedis,
            ["RabbitMQ:Host"] = _rabbitMq.Hostname,
            ["RabbitMQ:Port"] = _rabbitMq.GetMappedPublicPort(5672).ToString(),
            ["RabbitMQ:VirtualHost"] = "/",
            ["RabbitMQ:UserName"] = RabbitMqBuilder.DefaultUsername,
            ["RabbitMQ:Password"] = RabbitMqBuilder.DefaultPassword,
            // Sufixo próprio por teste: filas e exchanges não se misturam entre testes.
            ["RabbitMQ:Ambiente"] = ambienteMensageria,
            // A partida do webhook (T1.4) olha o banco compartilhado: ligada em todo host, enfileiraria Projetos de outros testes.
            ["Webhook:Partida:Ligada"] = "false"
        };

        public async ValueTask InitializeAsync()
        {
            await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync(), _redis.StartAsync());

            await using (var admin = await ConnectionMultiplexer.ConnectAsync(RedisAdminConnectionString))
            {
                await admin.GetDatabase().ExecuteAsync(
                    "ACL", "SETUSER", UsuarioRedis, "on", $">{SenhaRedis}", $"~{PrefixoRedis}*", $"&{PrefixoRedis}*",
                    "+@all", "-@dangerous", "-scan");
            }

            await MigrarAsync();
        }

        // O Migrate cria o banco quando ele não existe.
        private async Task MigrarAsync()
        {
            var opcoes = new DbContextOptionsBuilder<EsteiraContext>().UsarPostgres(ConnectionString).Options;
            await using var contexto = new EsteiraContext(opcoes, new SemDespacho());
            await contexto.Database.MigrateAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _postgres.DisposeAsync();
            await _rabbitMq.DisposeAsync();
            await _redis.DisposeAsync();
        }

        private sealed class SemDespacho : IDomainEventDispatcher
        {
            public Task DispatchAsync(IEnumerable<IDomainEvent> eventos, CancellationToken cancellationToken = default)
                => Task.CompletedTask;
        }
    }
}
