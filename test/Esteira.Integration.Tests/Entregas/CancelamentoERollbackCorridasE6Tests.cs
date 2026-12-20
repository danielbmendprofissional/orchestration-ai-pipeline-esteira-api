using System.Collections.Concurrent;
using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Cancelamento;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Infraestrutura;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.5 (critério 18), PostgreSQL real e barreira: pares de comandos concorrentes do Cancelamento e do Rollback. As duas chamadas leem o estado, esperam uma pela
    // outra no primeiro SaveChanges com mudanças e só então gravam. Os handlers rodam por MediatR/DI sem HTTP: o 409 é o `TipoErro.Conflict` do Result
    // (a Api o traduz); exceção escapando do handler seria o 500 e reprova o teste. Webhook e leitor nunca devolvem erro: o perdedor é medido pelo estado final.
    [Trait("Fatia", "E6")]
    public sealed class CancelamentoERollbackCorridasE6Tests : IAsyncLifetime
    {
        private static long _pipelineSeq = 9_700_000;
        private static long ProximaPipeline() => Interlocked.Increment(ref _pipelineSeq);

        private sealed class BarreiraDeGravacao : SaveChangesInterceptor
        {
            private volatile Barrier? _barreira;
            private readonly ConcurrentDictionary<Guid, bool> _jaEsperou = new();
            public static readonly AsyncLocal<bool> Participa = new();
            private int _semEncontro, _falhas;
            public int SemEncontro => _semEncontro;
            public int Falhas => _falhas;

            public void Armar(int participantes)
            {
                _jaEsperou.Clear();
                _semEncontro = 0;
                _falhas = 0;
                _barreira = new Barrier(participantes);
            }

            public void Desarmar() => _barreira = null;

            public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
            {
                if (_barreira is not null) Interlocked.Increment(ref _falhas);
                return Task.CompletedTask;
            }

            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                var barreira = _barreira;
                if (barreira is not null && Participa.Value && eventData.Context is EsteiraContext c && c.ChangeTracker.HasChanges() && _jaEsperou.TryAdd(c.ContextId.InstanceId, true))
                {
                    var encontrou = await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(10)), CancellationToken.None);
                    if (!encontrou) Interlocked.Increment(ref _semEncontro);
                }
                return result;
            }
        }

        private sealed class UsuarioDeTeste : IUsuarioAtual
        {
            public string Id { get; set; } = "sistema";
            public string Usuario => Id;
            public string Nome => "Pessoa de teste";
            public string Email => $"{Id}@x.com";
            public IReadOnlyList<string> Perfis => [];
            public bool EhMor => false;
        }

        private sealed class OpcoesLigadas : IOpcoesDaEntrega, IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E1bLigada => true;
            public bool E3Ligada => true;
            public bool E4Ligada => true;
            public bool E7Ligada => true;
            public bool E6Ligada => true;
        }

        private readonly InfraestruturaFixture _infra;
        private readonly BarreiraDeGravacao _barreira = new();
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly ConcurrentDictionary<long, string> _artefatos = new();
        private IHost _host = default!;

        public CancelamentoERollbackCorridasE6Tests(InfraestruturaFixture infra) => _infra = infra;

        public async ValueTask InitializeAsync()
        {
            _gitlab.ObterPipelineAsync(default!, default, default, default)
                .ReturnsForAnyArgs(c => Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(c.ArgAt<long>(2), "success")));
            _gitlab.ListarJobsDaPipelineAsync(default!, default, default, default)
                .ReturnsForAnyArgs(c => Result<IReadOnlyList<JobGitLabDto>>.Sucesso([new JobGitLabDto(c.ArgAt<long>(2) * 10, "flag", "success")]));
            _gitlab.ObterArtefatoDoJobAsync(default!, default, default, default!, default).ReturnsForAnyArgs(c =>
                _artefatos.TryGetValue(c.ArgAt<long>(2) / 10, out var json)
                    ? Result<string>.Sucesso(json)
                    : Result<string>.Falha(new Erro("gitlab.artefato-ausente", "sem artefato", TipoErro.NotFound)));

            _host = HostDeTeste.Criar(_infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(_infra.ConnectionString));
                s.ConfigureDbContext<EsteiraContext>(o => o.AddInterceptors(_barreira));
                s.AddScoped<UsuarioDeTeste>();
                s.AddScoped<IUsuarioAtual>(sp => sp.GetRequiredService<UsuarioDeTeste>());
                s.AddSingleton(_gitlab);
                s.AddSingleton(Substitute.For<IDescarteDoPainel>());
                s.AddSingleton(Substitute.For<IPublicadorDeEventos>());
                s.AddScoped<IOpcoesDaEntrega, OpcoesLigadas>();
                s.AddScoped<IOpcoesDeAprovacao, OpcoesLigadas>();
                s.AddScoped<IOpcoesDaOrquestracao, OpcoesLigadas>();
            });
            await _host.StartAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }

        // ---------- chamadas ----------

        private sealed record Desfecho(Result? Resultado, Exception? Excecao)
        {
            public bool Sucesso => Excecao is null && Resultado!.IsSuccess;
            public bool Conflito => Excecao is null && !Resultado!.IsSuccess && Resultado.Errors.All(e => e.Type == TipoErro.Conflict);
            public string Codigo => Excecao is not null ? $"EXCECAO {Excecao.GetType().Name}: {Excecao.Message}" : string.Join(",", Resultado!.Errors.Select(e => e.Code));
            public override string ToString() => Sucesso ? "sucesso" : Codigo;
        }

        private async Task<Desfecho> EnviarAsync(string sub, IBaseRequest comando)
        {
            try
            {
                await using var escopo = _host.Services.CreateAsyncScope();
                escopo.ServiceProvider.GetRequiredService<UsuarioDeTeste>().Id = sub;
                var resposta = await escopo.ServiceProvider.GetRequiredService<IMediator>().Send(comando, Ct);
                return new Desfecho((Result)resposta!, null);
            }
            catch (Exception ex)
            {
                return new Desfecho(null, ex);
            }
        }

        private async Task<Desfecho[]> CorrerAsync(params Func<Task<Desfecho>>[] chamadas)
        {
            _barreira.Armar(chamadas.Length);
            try
            {
                var feitos = await Task.WhenAll(chamadas.Select(c => Task.Run(() => { BarreiraDeGravacao.Participa.Value = true; return c(); }, Ct)));
                _barreira.SemEncontro.Should().Be(0, "as duas chamadas precisam se encontrar na barreira antes de gravar (senão não houve corrida)");
                return feitos;
            }
            finally
            {
                _barreira.Desarmar();
            }
        }

        private static void SemExcecao(Desfecho[] desfechos)
        {
            foreach (var d in desfechos)
                d.Excecao.Should().BeNull($"nenhuma corrida pode virar 500: {d}");
            foreach (var d in desfechos)
                (d.Sucesso || d.Conflito).Should().BeTrue($"o perdedor responde 409 (erro de negócio): {d}");
        }

        // Um aceito e um recusado (409), e o banco perdeu a corrida de verdade (não foi só a ordem de chegada).
        private void UmAceitoUmRecusado(Desfecho[] desfechos)
        {
            SemExcecao(desfechos);
            desfechos.Count(d => d.Sucesso).Should().Be(1, string.Join(" | ", desfechos.AsEnumerable()));
            desfechos.Count(d => d.Conflito).Should().Be(1, string.Join(" | ", desfechos.AsEnumerable()));
            (_barreira.Falhas >= 1 || desfechos.Any(d => !d.Sucesso)).Should().BeTrue("a corrida tem de ter perdido no banco, senão o teste não provou nada");
        }


        // ---------- cenário ----------

        private sealed class Cena
        {
            public Cenario Base = default!;
            public EntregaEntity EntregaDoRollback = default!;
            public FluxoEntity FluxoDoRollback = default!;
            public long AplicacaoId => Base.Id;
            public long ProjetoId => Base.Pipeline.Projeto.Id;
        }

        private const string Motivo = "motivo com mais de dez caracteres";

        private async Task<Cena> CenaAsync()
        {
            var c = new Cena { Base = await new ExcecoesHttp(_infra).CriarAsync() };
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            foreach (var sub in new[] { c.Base.Publicador, c.Base.Aprovador })
                ctx.Add(PessoaEntity.Criar(sub, "Pessoa", $"{sub}@x.com", Agora));
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        // O Fluxo da Cenário (CenarioDePipeline) vira a versão publicada (alvo do rollback): prd concluida com SHA. Uma segunda Entrega do mesmo Projeto traz o
        // Fluxo mais novo, também publicado: é ele que a corrida reverte.
        private async Task PublicarAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var alvo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Base.Pipeline.Fluxo.PublicId, Ct))!;
            alvo.RegistrarSha(Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            alvo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(ProximaPipeline(), Agora).IsSuccess.Should().BeTrue();
            alvo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();

            var aplicacao = await ctx.Set<AplicacaoEntity>().SingleAsync(a => a.Id == c.AplicacaoId, Ct);
            var pessoa = await ctx.Set<PessoaEntity>().SingleAsync(p => p.Sub == c.Base.Publicador, Ct);
            var projeto = await ctx.Set<ProjetoEntity>().SingleAsync(p => p.Id == c.ProjetoId, Ct);
            var entrega = EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B7", false)])], Agora.AddHours(1)).Value;
            await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
            await ctx.SaveChangesAsync(Ct);

            var novo = entrega.Fluxos[0];
            novo.RegistrarSha(new string('b', 40)).IsSuccess.Should().BeTrue();
            novo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(ProximaPipeline(), Agora.AddHours(1)).IsSuccess.Should().BeTrue();
            novo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddHours(1).AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            (c.EntregaDoRollback, c.FluxoDoRollback) = (entrega, novo);
        }

        // qa aguardando aprovação (o estado em que aprovar e cancelar disputam o Fluxo).
        private async Task QaAguardandoAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Base.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(ProximaPipeline(), Agora).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
        }

        private Task<Desfecho> CancelarAsync(string sub, Cena c)
            => EnviarAsync(sub, new CancelarFluxoCommand(c.Base.Pipeline.Entrega.PublicId, c.Base.Pipeline.Fluxo.PublicId, "absorver", Motivo, null));

        private Task<Desfecho> AprovarQaAsync(string sub, Cena c)
            => EnviarAsync(sub, new AprovarEtapaCommand(c.Base.Pipeline.Entrega.PublicId, c.Base.Pipeline.Fluxo.PublicId, "qa", null));

        private Task<Desfecho> RollbackAsync(string sub, Cena c)
            => EnviarAsync(sub, new PedirRollbackCommand(c.EntregaDoRollback.PublicId, c.FluxoDoRollback.PublicId, Motivo, false, null));

        // ---------- (1) cancelar × cancelar ----------

        [Fact, DisplayName("18 (1): dois Cancelar do mesmo Fluxo: um aceito, o outro 409; um só cancelamento gravado")]
        public async Task CancelarXCancelar()
        {
            var c = await CenaAsync();

            var r = await CorrerAsync(() => CancelarAsync(c.Base.Publicador, c), () => CancelarAsync(c.Base.Publicador, c));

            UmAceitoUmRecusado(r);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = await ctx.Set<FluxoEntity>().AsNoTracking().SingleAsync(f => f.PublicId == c.Base.Pipeline.Fluxo.PublicId, Ct);
            fluxo.Cancelado.Should().BeTrue();
            fluxo.DestinoDoCodigo.Should().Be(DestinoDoCodigo.Absorver);
        }

        // ---------- (2) cancelar × aprovar ----------

        [Fact, DisplayName("18 (2): Cancelar × aprovar o qa do mesmo Fluxo: uma decisão ganha e a outra 409; nunca Fluxo cancelado com o qa aprovado")]
        public async Task CancelarXAprovar()
        {
            var c = await CenaAsync();
            await QaAguardandoAsync(c);

            var r = await CorrerAsync(() => CancelarAsync(c.Base.Publicador, c), () => AprovarQaAsync(c.Base.Aprovador, c));

            UmAceitoUmRecusado(r);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = await ctx.Set<FluxoEntity>().AsNoTracking().Include(f => f.Etapas).SingleAsync(f => f.PublicId == c.Base.Pipeline.Fluxo.PublicId, Ct);
            if (fluxo.Cancelado)
                fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().NotBe(EstadoEtapa.Concluido, "Fluxo cancelado nunca recebe decisão nova");
            else
                fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Concluido);
        }

        // ---------- (3) rollback × rollback ----------

        [Fact, DisplayName("18 (3): dois Rollback do mesmo Fluxo/Projeto: um aceito, o outro 409; um só rollback aberto e uma só Ação reverter")]
        public async Task RollbackXRollback()
        {
            var c = await CenaAsync();
            await PublicarAsync(c);

            var r = await CorrerAsync(() => RollbackAsync(c.Base.Publicador, c), () => RollbackAsync(c.Base.Publicador, c));

            UmAceitoUmRecusado(r);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<RollbackDoProjetoEntity>().AsNoTracking().Where(x => x.ProjetoId == c.ProjetoId && x.EncerradoEm == null).CountAsync(Ct)).Should().Be(1);
            (await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.AplicacaoId == c.AplicacaoId && a.Tipo == TipoAcaoBot.Reverter).CountAsync(Ct)).Should().Be(1);
        }
    }
}
