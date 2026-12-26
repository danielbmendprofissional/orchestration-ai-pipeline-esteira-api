using AwesomeAssertions;
using Esteira.Api.Seguranca;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Esteira.Integration.Tests.Http
{
    // Critério 7 da X5 (unitário): chamadas simultâneas com o cache vencido executam as verificações uma vez só.
    [Trait("Fatia", "X5")]
    public sealed class HealthComCacheX5Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // Verificações de mentira: cada execução fica presa até o teste liberar.
        private sealed class VerificacoesPresas : HealthCheckService
        {
            private int _execucoes;

            public int Execucoes => _execucoes;

            public TaskCompletionSource Liberar { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Explodir { get; set; }

            public override async Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _execucoes);
                await Liberar.Task.WaitAsync(cancellationToken);

                if (Explodir)
                    throw new InvalidOperationException("falhou");

                return new HealthReport(new Dictionary<string, HealthReportEntry>(), HealthStatus.Unhealthy, TimeSpan.Zero);
            }
        }

        private sealed class Relogio : TimeProvider
        {
            private long _agora;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp() => Interlocked.Read(ref _agora);

            public void Avancar(TimeSpan quanto) => Interlocked.Add(ref _agora, quanto.Ticks);
        }

        private readonly VerificacoesPresas _verificacoes = new();
        private readonly Relogio _relogio = new();

        private HealthComCache Criar() => new(_verificacoes, TimeSpan.FromSeconds(10), _relogio);

        private Task<HealthReport>[] ChamarJuntas(HealthComCache cache, int quantas)
        {
            using var barreira = new Barrier(quantas);
            var chamadas = new Task<HealthReport>[quantas];
            var linhas = Enumerable.Range(0, quantas).Select(i => new Thread(() =>
            {
                barreira.SignalAndWait();
                chamadas[i] = cache.CheckHealthAsync(null, Ct);
            })).ToList();

            linhas.ForEach(l => l.Start());
            linhas.ForEach(l => l.Join());
            return chamadas;
        }

        [Fact]
        public async Task Chamadas_simultaneas_com_o_cache_vencido_executam_as_verificacoes_uma_vez_so()
        {
            var cache = Criar();

            var primeiras = ChamarJuntas(cache, 16);
            _verificacoes.Liberar.SetResult();
            var relatorios = await Task.WhenAll(primeiras);

            _verificacoes.Execucoes.Should().Be(1);
            relatorios.Distinct().Should().ContainSingle();

            // Dentro da validade, o resultado (mesmo não saudável) é reaproveitado; vencida, executa uma vez de novo.
            _relogio.Avancar(TimeSpan.FromSeconds(9));
            (await cache.CheckHealthAsync(null, Ct)).Should().BeSameAs(relatorios[0]);
            _verificacoes.Execucoes.Should().Be(1);

            _relogio.Avancar(TimeSpan.FromSeconds(1));
            var depois = await Task.WhenAll(ChamarJuntas(cache, 16));

            _verificacoes.Execucoes.Should().Be(2);
            depois.Distinct().Should().ContainSingle().Which.Should().NotBeSameAs(relatorios[0]);
        }

        [Fact]
        public async Task Desistencia_de_quem_chamou_primeiro_nao_cancela_a_execucao_das_outras()
        {
            var cache = Criar();
            using var desistencia = CancellationTokenSource.CreateLinkedTokenSource(Ct);

            var primeira = cache.CheckHealthAsync(null, desistencia.Token);
            var segunda = cache.CheckHealthAsync(null, Ct);
            await desistencia.CancelAsync();
            _verificacoes.Liberar.SetResult();

            await FluentActions.Awaiting(() => primeira).Should().ThrowAsync<OperationCanceledException>();
            (await segunda).Status.Should().Be(HealthStatus.Unhealthy);
            _verificacoes.Execucoes.Should().Be(1);
        }

        [Fact]
        public async Task Execucao_que_estoura_nao_fica_no_cache()
        {
            var cache = Criar();
            _verificacoes.Explodir = true;
            _verificacoes.Liberar.SetResult();

            await FluentActions.Awaiting(() => cache.CheckHealthAsync(null, Ct)).Should().ThrowAsync<InvalidOperationException>();
            _verificacoes.Explodir = false;

            (await cache.CheckHealthAsync(null, Ct)).Status.Should().Be(HealthStatus.Unhealthy);
            _verificacoes.Execucoes.Should().Be(2);
        }
    }
}
