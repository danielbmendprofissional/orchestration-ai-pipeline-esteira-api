using System.ComponentModel;
using System.Data.Common;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // X6.5, PostgreSQL real: outra passada da reconciliação comita entre a conferência "a ocupação listada ainda é a vigente" e a liberação.
    // Banco próprio: a intercalação é marcada pela 2ª listagem das ocupações da passada, que só é a do Fluxo do teste se não houver sobra de outros.
    [Trait("Fatia", "X6")]
    public sealed class ReconciliacaoCorridaX6Tests : IAsyncLifetime, IClassFixture<BancoProprio>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime Antes = DateTime.UtcNow.AddHours(-2);

        private sealed class UsuarioDeTeste : IUsuarioAtual
        {
            public string Id => "sistema";
            public string Usuario => Id;
            public string Nome => "Pessoa de teste";
            public string Email => "sistema@x.com";
            public IReadOnlyList<string> Perfis => [];
            public bool EhMor => false;
        }

        private sealed class OpcoesLigadas : IOpcoesDaEntrega, IOpcoesDaOrquestracao
        {
            public bool E1bLigada => true;
            public bool E4Ligada => true;
        }

        // Roda `NoMeio` logo depois da 2ª listagem das ocupações da produção (a conferência feita dentro da transação).
        private sealed class IntercalarNaConferencia : DbCommandInterceptor
        {
            public static readonly AsyncLocal<bool> Ligada = new();
            public Func<Task>? NoMeio;
            private int _listagens;

            public override async ValueTask<DbDataReader> ReaderExecutedAsync(
                DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
            {
                if (Ligada.Value && command.CommandText.Contains("OcupacaoAmbiente") && command.CommandText.Contains("ORDER BY")
                    && ++_listagens == 2 && NoMeio is not null)
                    await NoMeio();
                return result;
            }
        }

        private readonly InfraestruturaFixture _infra;
        private readonly IntercalarNaConferencia _intercalar = new();
        private IHost _host = default!;

        public ReconciliacaoCorridaX6Tests(BancoProprio banco) => _infra = banco.Infra;

        public async ValueTask InitializeAsync()
        {
            _host = HostDeTeste.Criar(_infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(_infra.ConnectionString));
                s.ConfigureDbContext<EsteiraContext>(o => o.AddInterceptors(_intercalar));
                s.AddScoped<IUsuarioAtual, UsuarioDeTeste>();
                s.AddSingleton(GitLabDaLiberacaoFalso.Novo());
                s.AddSingleton(Substitute.For<IDescarteDoPainel>());
                s.AddSingleton(Substitute.For<IPublicadorDeEventos>());
                s.AddScoped<IOpcoesDaEntrega, OpcoesLigadas>();
                s.AddScoped<IOpcoesDaOrquestracao, OpcoesLigadas>();
            });
            await _host.StartAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }

        private async Task<int> PassadaAsync()
        {
            await using var escopo = _host.Services.CreateAsyncScope();
            return await escopo.ServiceProvider.GetRequiredService<ReconciliadorDaProducao>().ExecutarAsync(Ct);
        }

        [Fact, DisplayName("13: outra passada libera e promove entre a conferência e a liberação: a passada atrasada não solta a ocupação do Fluxo promovido")]
        public async Task PassadaAtrasadaNaoSoltaOPromovido()
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            var a = c.Fluxo;
            var b = await c.OutroFluxoAsync(_infra);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var fluxoA = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(a.PublicId, Ct))!;
                var prd = fluxoA.Etapa(EtapaDoFluxo.Prd);
                prd.IniciarExecucao(9_300_001, Antes).IsSuccess.Should().BeTrue();
                prd.AplicarStatusDaPipeline("success", Antes.AddMinutes(1)).IsSuccess.Should().BeTrue();
                var ocupacao = OcupacaoAmbienteEntity.Reservar(null, c.Projeto.Id, AmbienteDeploy.Producao, a.Id, Antes).Value!;
                ctx.Add(ocupacao);
                ctx.Add(FilaAmbienteEntity.Entrar(ocupacao, [], c.Projeto.Id, AmbienteDeploy.Producao, b.Id, Antes.AddMinutes(2)).Value!);
                await ctx.SaveChangesAsync(Ct);
            }

            var daOutra = -1;
            _intercalar.NoMeio = async () =>
            {
                IntercalarNaConferencia.Ligada.Value = false;
                daOutra = await Task.Run(PassadaAsync, Ct);
            };

            IntercalarNaConferencia.Ligada.Value = true;
            var daAtrasada = await PassadaAsync();

            daOutra.Should().Be(1, "a outra passada precisa ter liberado e promovido no meio, senão não houve corrida");
            await using var leitura = ContextoDoCadastro.Novo(_infra);
            var ocupantes = await leitura.Set<OcupacaoAmbienteEntity>().AsNoTracking()
                .Where(o => o.ProjetoId == c.Projeto.Id && o.Ambiente == AmbienteDeploy.Producao).Select(o => o.FluxoId).ToListAsync(Ct);
            ocupantes.Should().Equal(b.Id);
            daAtrasada.Should().Be(0, "a ocupação que ela listou já não existe");
        }
    }
}
