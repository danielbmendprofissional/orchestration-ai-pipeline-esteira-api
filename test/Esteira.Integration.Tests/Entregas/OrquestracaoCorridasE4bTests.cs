using System.Collections.Concurrent;
using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Pipeline;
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
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E4b.7 (critério 18), PostgreSQL real e barreira: cada par do critério. As duas chamadas leem o estado, esperam uma pela outra no primeiro
    // SaveChanges com mudanças e só então gravam. Os handlers rodam por MediatR/DI sem HTTP: o 409 é o `TipoErro.Conflict` do Result (a Api o traduz);
    // exceção escapando do handler seria o 500 e reprova o teste. Webhook e reconciliador nunca devolvem erro: o perdedor é medido pelo estado final.
    [Trait("Fatia", "E4b")]
    [Collection("ReconciliadorDaProducao")] // a passada varre o banco inteiro: estas classes não rodam em paralelo entre si
    public sealed class OrquestracaoCorridasE4bTests : IAsyncLifetime
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static long _pipelineSeq = 9_500_000;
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
            public bool E4bLigada => true;
        }

        private readonly InfraestruturaFixture _infra;
        private readonly BarreiraDeGravacao _barreira = new();
        private IHost _host = default!;

        public OrquestracaoCorridasE4bTests(InfraestruturaFixture infra) => _infra = infra;

        public async ValueTask InitializeAsync()
        {
            _host = HostDeTeste.Criar(_infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(_infra.ConnectionString));
                s.ConfigureDbContext<EsteiraContext>(o => o.AddInterceptors(_barreira));
                s.AddScoped<UsuarioDeTeste>();
                s.AddScoped<IUsuarioAtual>(sp => sp.GetRequiredService<UsuarioDeTeste>());
                s.AddSingleton(GitLabDaLiberacaoFalso.Novo());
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

        // ---------- cenário ----------

        private sealed record Alvo(Guid EntregaPublicId, Guid FluxoPublicId, long FluxoId);

        private sealed class Cena
        {
            public CenarioDePipeline Pipeline = default!;
            public string Aprovador = default!, Publicador = default!;
            public List<Alvo> Fluxos = [];
            public long ProjetoId => Pipeline.Projeto.Id;
            public Alvo this[int i] => Fluxos[i];
        }

        private async Task<Cena> CenaAsync(int fluxos)
        {
            var c = new Cena { Pipeline = await CenarioDePipeline.CriarAsync(_infra) };
            c.Aprovador = $"sub-a-{Guid.NewGuid():N}";
            c.Publicador = $"sub-p-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var aplicacaoId = c.Pipeline.Aplicacao.Id;
            foreach (var (sub, papel) in new[] { (c.Aprovador, PapelAplicacao.AprovadorTecnico), (c.Publicador, PapelAplicacao.Publicador) })
            {
                ctx.Add(PessoaEntity.Criar(sub, "Pessoa de teste", $"{sub}@x.com", CenarioDeEntrega.T0));
                ctx.Add(PapelAplicacaoEntity.Criar(aplicacaoId, sub, papel));
            }
            await ctx.SaveChangesAsync(Ct);

            c.Fluxos.Add(new Alvo(c.Pipeline.Entrega.PublicId, c.Pipeline.Fluxo.PublicId, c.Pipeline.Fluxo.Id));
            for (var i = 1; i < fluxos; i++)
            {
                var novo = await c.Pipeline.OutroFluxoAsync(_infra);
                var entrega = await ctx.Set<EntregaEntity>().AsNoTracking().SingleAsync(e => e.Id == novo.EntregaId, Ct);
                c.Fluxos.Add(new Alvo(entrega.PublicId, novo.PublicId, novo.Id));
            }

            return c;
        }

        private static DateTime Hora(int minutos) => DateTime.UtcNow.AddHours(-2).AddMinutes(minutos);

        private async Task<(FluxoEntity Fluxo, EsteiraContext Ctx)> CarregarAsync(Alvo alvo)
        {
            var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(alvo.FluxoPublicId, Ct))!;
            return (fluxo, ctx);
        }

        // qa e hml aprovados, prd aguardando-aprovacao (a vez do Publicador).
        private async Task ProntoParaProducaoAsync(Cena c, Alvo alvo)
        {
            var (fluxo, ctx) = await CarregarAsync(alvo);
            await using (ctx)
            {
                var aprovador = await ctx.Set<PessoaEntity>().SingleAsync(p => p.Sub == c.Aprovador, Ct);
                fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
                qa.IniciarExecucao(ProximaPipeline(), Hora(0)).IsSuccess.Should().BeTrue();
                qa.AplicarStatusDaPipeline("success", Hora(1)).IsSuccess.Should().BeTrue();
                qa.Aprovar(aprovador, c.Pipeline.Pessoa.Id, false, null, Hora(2)).IsSuccess.Should().BeTrue();
                var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
                hml.IniciarExecucao(ProximaPipeline(), Hora(3)).IsSuccess.Should().BeTrue();
                hml.AplicarStatusDaPipeline("success", Hora(4)).IsSuccess.Should().BeTrue();
                hml.Aprovar(aprovador, c.Pipeline.Pessoa.Id, false, null, Hora(5)).IsSuccess.Should().BeTrue();
                fluxo.AplicarAprovacao(Hora(6)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
        }

        private async Task PrdExecutandoAsync(Alvo alvo, long pipeline)
        {
            var (fluxo, ctx) = await CarregarAsync(alvo);
            await using (ctx)
            {
                fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(pipeline, Hora(10)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
        }

        private async Task PrdConcluidaAsync(Alvo alvo)
        {
            var (fluxo, ctx) = await CarregarAsync(alvo);
            await using (ctx)
            {
                fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Hora(20)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
        }

        private async Task DarVersaoAsync(Alvo alvo, string versao)
        {
            var (fluxo, ctx) = await CarregarAsync(alvo);
            await using (ctx)
            {
                fluxo.AtribuirVersao(VersaoPublicada.Criar(versao).Value).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
        }

        // Fluxo com número, prd concluída (confirmada e executada sem passar pelo orquestrador) e, opcionalmente, o rótulo que falhou.
        // A Ação `rotular` da tentativa 0 já existe, confirmada com a pipeline `pipelineDoRotulo` (antiga o bastante para não travar o Reaplicar).
        private async Task<long> ConcluidoComRotuloAsync(Cena c, Alvo alvo, bool falhou, long pipelineDoRotulo)
        {
            var (fluxo, ctx) = await CarregarAsync(alvo);
            await using (ctx)
            {
                var publicador = await ctx.Set<PessoaEntity>().SingleAsync(p => p.Sub == c.Publicador, Ct);
                fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", Hora(0));
                fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", Hora(0));
                fluxo.AplicarAprovacao(Hora(1)).IsSuccess.Should().BeTrue();
                var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
                prd.Confirmar(publicador, long.MaxValue, true, null, Hora(2)).IsSuccess.Should().BeTrue();
                prd.IniciarExecucao(ProximaPipeline(), Hora(3)).IsSuccess.Should().BeTrue();
                prd.AplicarStatusDaPipeline("success", Hora(4)).IsSuccess.Should().BeTrue();
                fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();
                if (falhou)
                    fluxo.RegistrarRotuloFalhou(Hora(6));
                var acao = AcaoBotEntity.CriarDeFluxo(c.Pipeline.Aplicacao.Id, c.ProjetoId, fluxo.Id, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, 0, publicador.Id, Hora(5)).Value;
                acao.Iniciar(Hora(5)).IsSuccess.Should().BeTrue();
                acao.RegistrarPipeline(pipelineDoRotulo);
                acao.Confirmar(Hora(5)).IsSuccess.Should().BeTrue();
                ctx.Add(acao);
                await ctx.SaveChangesAsync(Ct);
                return fluxo.Id;
            }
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

        private Task<Desfecho> ConfirmarAsync(string sub, Alvo a) => EnviarAsync(sub, new ConfirmarProducaoCommand(a.EntregaPublicId, a.FluxoPublicId, null));
        private Task<Desfecho> AlterarTipoAsync(string sub, Alvo a, string tipo) => EnviarAsync(sub, new AlterarTipoDaMudancaCommand(a.EntregaPublicId, a.FluxoPublicId, tipo));
        private Task<Desfecho> ReaplicarAsync(string sub, Alvo a) => EnviarAsync(sub, new ReaplicarRotuloCommand(a.EntregaPublicId, a.FluxoPublicId));

        private async Task<Desfecho> AbrirRotuloAsync(Cena c, Alvo a, long pipeline, string versao)
        {
            try
            {
                await using var escopo = _host.Services.CreateAsyncScope();
                var r = await escopo.ServiceProvider.GetRequiredService<IAbrirPipeline>().ExecutarAsync(
                    new AbrirPipelineEntrada("rotulo", "", a.EntregaPublicId, a.FluxoPublicId, CenarioDePipeline.Sha, c.Pipeline.Caminho,
                        pipeline.ToString(), versao, null, null, false), Ct);
                return new Desfecho(r, null);
            }
            catch (Exception ex)
            {
                return new Desfecho(null, ex);
            }
        }

        private async Task WebhookAsync(Cena c, long pipeline, string status)
        {
            await using var escopo = _host.Services.CreateAsyncScope();
            var fim = DateTime.UtcNow.AddMinutes(-1).ToString("yyyy-MM-dd HH:mm:ss") + " UTC";
            var corpo = $$$"""{"object_attributes":{"id":{{{pipeline}}},"status":"{{{status}}}","ref":"main","sha":"{{{CenarioDePipeline.Sha}}}","finished_at":"{{{fim}}}"},"project":{"path_with_namespace":"{{{c.Pipeline.Caminho}}}"}}""";
            var r = await escopo.ServiceProvider.GetRequiredService<ITratadorDeWebhookGitLab>().TratarAsync("Pipeline Hook", corpo, Ct);
            r.IsSuccess.Should().BeTrue();
        }

        private async Task<int> ReconciliarAsync()
        {
            await using var escopo = _host.Services.CreateAsyncScope();
            return await escopo.ServiceProvider.GetRequiredService<ReconciliadorDaProducao>().ExecutarAsync(Ct);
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

        private async Task CorrerSemResultadoAsync(params Func<Task>[] chamadas)
        {
            _barreira.Armar(chamadas.Length);
            try
            {
                await Task.WhenAll(chamadas.Select(c => Task.Run(() => { BarreiraDeGravacao.Participa.Value = true; return c(); }, Ct)));
                _barreira.SemEncontro.Should().Be(0, "as duas chamadas precisam se encontrar na barreira antes de gravar");
            }
            finally
            {
                _barreira.Desarmar();
            }
        }

        // ---------- leitura do estado ----------

        private sealed record Estado(List<long> Ocupantes, List<long> Fila, List<AcaoBotEntity> Acoes, Dictionary<long, FluxoEntity> Fluxos);

        private async Task<Estado> LerAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var ids = c.Fluxos.Select(f => f.FluxoId).ToList();
            var ocupantes = await ctx.Set<OcupacaoAmbienteEntity>().AsNoTracking().Where(o => o.ProjetoId == c.ProjetoId && o.Ambiente == AmbienteDeploy.Producao).Select(o => o.FluxoId).ToListAsync(Ct);
            var fila = await ctx.Set<FilaAmbienteEntity>().AsNoTracking().Where(f => f.ProjetoId == c.ProjetoId && f.Ambiente == AmbienteDeploy.Producao).OrderBy(f => f.Id).Select(f => f.FluxoId).ToListAsync(Ct);
            var acoes = await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.FluxoId != null && ids.Contains(a.FluxoId.Value)).ToListAsync(Ct);
            var fluxos = await ctx.Set<FluxoEntity>().AsNoTracking().Include(f => f.Etapas).Where(f => ids.Contains(f.Id)).ToDictionaryAsync(f => f.Id, Ct);
            return new Estado(ocupantes, fila, acoes, fluxos);
        }

        private static int Acoes(Estado e, long fluxoId, TipoAcaoBot tipo) => e.Acoes.Count(a => a.FluxoId == fluxoId && a.Tipo == tipo);

        private static void SemExcecao(Desfecho[] desfechos)
        {
            foreach (var d in desfechos)
                d.Excecao.Should().BeNull($"nenhuma corrida pode virar 500: {d}");
            foreach (var d in desfechos)
                (d.Sucesso || d.Conflito).Should().BeTrue($"o perdedor responde 409 (erro de negócio): {d}");
        }

        private void HouvePerdedor(Desfecho[] desfechos)
            => (_barreira.Falhas >= 1 || desfechos.Any(d => !d.Sucesso)).Should().BeTrue("a corrida tem de ter perdido no banco, senão o teste não provou nada");

        // Invariantes do critério 18: nunca dois Fluxos do Projeto com o mesmo número; quem ocupa a produção tem número; quem espera não tem;
        // no máximo um ocupante; ninguém duas vezes na fila.
        private static void InvarianteDeVersao(Estado e, string motivo)
        {
            var numeros = e.Fluxos.Values.Where(f => f.Versao is not null).Select(f => f.Versao!).ToList();
            numeros.Should().OnlyHaveUniqueItems($"nunca dois Fluxos com o mesmo número ({motivo}): {string.Join(",", numeros)}");
            e.Ocupantes.Count.Should().BeLessThanOrEqualTo(1, motivo);
            e.Fila.Should().OnlyHaveUniqueItems(motivo);
            foreach (var o in e.Ocupantes)
                e.Fluxos[o].Versao.Should().NotBeNull($"quem ocupa a produção tem número ({motivo})");
            foreach (var f in e.Fila)
                e.Fluxos[f].Versao.Should().BeNull($"quem espera na fila não tem número ({motivo})");
        }

        // ---------- (1) dois Fluxos do mesmo Projeto reservando a produção ----------

        [Fact, DisplayName("18 (1): dois Fluxos do mesmo Projeto confirmam a produção juntos: um ocupa com 1.0.0, o outro espera sem número, ninguém repete número")]
        public async Task DoisFluxosReservandoAProducaoE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                foreach (var f in c.Fluxos) await ProntoParaProducaoAsync(c, f);

                var desfechos = await CorrerAsync(() => ConfirmarAsync(c.Publicador, c[0]), () => ConfirmarAsync(c.Publicador, c[1]));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                InvarianteDeVersao(e, motivo);
                e.Ocupantes.Should().ContainSingle(motivo);
                e.Fluxos[e.Ocupantes[0]].Versao.Should().Be("1.0.0", motivo);
                Acoes(e, e.Ocupantes[0], TipoAcaoBot.Promover).Should().Be(1, motivo);
                for (var i = 0; i < 2; i++)
                    if (desfechos[i].Sucesso && !e.Ocupantes.Contains(c[i].FluxoId))
                        e.Fila.Should().Contain(c[i].FluxoId, $"quem foi aceito e não ocupa espera na fila ({motivo})");
            }
        }

        // ---------- (2) promoção da fila × confirmação de outro ----------

        [Fact, DisplayName("18 (2): promoção do primeiro da fila (webhook da prd) e confirmação de outro Fluxo ao mesmo tempo: uma reserva só, números distintos, nada se perde")]
        public async Task PromocaoDaFilaContraConfirmacaoDeOutroE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(3);
                foreach (var f in c.Fluxos) await ProntoParaProducaoAsync(c, f);
                (await ConfirmarAsync(c.Publicador, c[0])).Sucesso.Should().BeTrue();
                (await ConfirmarAsync(c.Publicador, c[1])).Sucesso.Should().BeTrue();
                var pipeline = ProximaPipeline();
                await PrdExecutandoAsync(c[0], pipeline);
                (await LerAsync(c)).Fluxos[c[0].FluxoId].Versao.Should().Be("1.0.0");

                Desfecho confirmar = default!;
                await CorrerSemResultadoAsync(
                    () => WebhookAsync(c, pipeline, "success"),
                    async () => confirmar = await ConfirmarAsync(c.Publicador, c[2]));

                confirmar.Excecao.Should().BeNull($"Confirmar nunca é 500: {confirmar}");
                (confirmar.Sucesso || confirmar.Conflito).Should().BeTrue($"{confirmar}");
                // O webhook que perde a corrida grava só o status; a reconciliação termina a liberação.
                for (var passada = 0; passada < 3; passada++)
                    await ReconciliarAsync();

                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}: {confirmar}";
                InvarianteDeVersao(e, motivo);
                e.Fluxos[c[0].FluxoId].Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido, motivo);
                e.Ocupantes.Should().ContainSingle(motivo);
                new[] { c[1].FluxoId, c[2].FluxoId }.Should().Contain(e.Ocupantes[0], motivo);
                Acoes(e, e.Ocupantes[0], TipoAcaoBot.Promover).Should().Be(1, motivo);
                Acoes(e, c[0].FluxoId, TipoAcaoBot.Rotular).Should().Be(1, $"a prd concluída pede o rótulo uma vez ({motivo})");
                if (confirmar.Sucesso)
                    (e.Ocupantes.Contains(c[2].FluxoId) || e.Fila.Contains(c[2].FluxoId)).Should().BeTrue($"quem confirmou ocupa ou espera ({motivo})");
            }
        }

        // ---------- (3) Alterar tipo × Confirmar ----------

        [Fact, DisplayName("18 (3): Alterar tipo e Confirmar a produção ao mesmo tempo: só um vence e o número sempre bate com o tipo final")]
        public async Task AlterarTipoContraConfirmarE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                await ProntoParaProducaoAsync(c, c[0]);
                await DarVersaoAsync(c[1], "1.0.0");

                var desfechos = await CorrerAsync(() => AlterarTipoAsync(c.Publicador, c[0], "major"), () => ConfirmarAsync(c.Publicador, c[0]));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                desfechos.Count(d => d.Sucesso).Should().Be(1, motivo);
                InvarianteDeVersao(e, motivo);
                var f = e.Fluxos[c[0].FluxoId];
                if (desfechos[1].Sucesso)
                {
                    f.TipoMudanca.Should().Be(TipoMudanca.Minor, $"Confirmar venceu: o tipo trava ({motivo})");
                    f.Versao.Should().Be("1.1.0", motivo);
                }
                else
                {
                    f.TipoMudanca.Should().Be(TipoMudanca.Major, motivo);
                    f.Versao.Should().BeNull($"Confirmar perdeu: nenhum número gravado ({motivo})");
                    f.Etapa(EtapaDoFluxo.Prd).ConfirmadaEm.Should().BeNull(motivo);
                }
            }
        }

        [Fact, DisplayName("18 (3): Alterar tipo e Confirmar com a produção ocupada por outro Fluxo (vai para a fila): só um vence, o tipo nunca muda depois da confirmação")]
        public async Task AlterarTipoContraConfirmarNaFilaE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                foreach (var f0 in c.Fluxos) await ProntoParaProducaoAsync(c, f0);
                (await ConfirmarAsync(c.Publicador, c[1])).Sucesso.Should().BeTrue("o outro Fluxo ocupa a produção");

                var desfechos = await CorrerAsync(() => AlterarTipoAsync(c.Publicador, c[0], "major"), () => ConfirmarAsync(c.Publicador, c[0]));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                desfechos.Count(d => d.Sucesso).Should().Be(1, motivo);
                InvarianteDeVersao(e, motivo);
                var f = e.Fluxos[c[0].FluxoId];
                var confirmada = f.Etapa(EtapaDoFluxo.Prd).ConfirmadaEm is not null;
                confirmada.Should().Be(desfechos[1].Sucesso, motivo);
                f.TipoMudanca.Should().Be(confirmada ? TipoMudanca.Minor : TipoMudanca.Major, $"o tipo trava com a confirmação ({motivo})");
            }
        }

        // ---------- (4) Reaplicar × webhook do rotulo ----------

        [Fact, DisplayName("18 (4): Reaplicar e o webhook de sucesso do rotulo ao mesmo tempo: sem 500, termina rotulado, tentativas coerentes com quem venceu")]
        public async Task ReaplicarContraWebhookDoRotuloE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(1);
                var pipelineDoRotulo = ProximaPipeline();
                await ConcluidoComRotuloAsync(c, c[0], falhou: true, pipelineDoRotulo);

                Desfecho reaplicar = default!;
                await CorrerSemResultadoAsync(
                    () => WebhookAsync(c, pipelineDoRotulo, "success"),
                    async () => reaplicar = await ReaplicarAsync(c.Publicador, c[0]));

                reaplicar.Excecao.Should().BeNull($"Reaplicar nunca é 500: {reaplicar}");
                (reaplicar.Sucesso || reaplicar.Conflito).Should().BeTrue($"{reaplicar}");
                var e = await LerAsync(c);
                var f = e.Fluxos[c[0].FluxoId];
                var motivo = $"rodada {rodada}: {reaplicar}";
                f.RotuladoEm.Should().NotBeNull($"o resultado do rotulo não se perde ({motivo})");
                f.RotuloFalhouEm.Should().BeNull(motivo);
                f.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido, "o rótulo nunca mexe na Etapa prd");
                f.TentativasDeRotulo.Should().Be(reaplicar.Sucesso ? 1 : 0, motivo);
                Acoes(e, f.Id, TipoAcaoBot.Rotular).Should().Be(reaplicar.Sucesso ? 2 : 1, motivo);
            }
        }

        // ---------- (5) duas chamadas de Reaplicar ----------

        [Fact, DisplayName("18 (5): duas chamadas de Reaplicar ao mesmo tempo: uma Ação nova, tentativa 1, a segunda recebe 409")]
        public async Task DuasChamadasDeReaplicarE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(1);
                await ConcluidoComRotuloAsync(c, c[0], falhou: true, ProximaPipeline());

                var desfechos = await CorrerAsync(() => ReaplicarAsync(c.Publicador, c[0]), () => ReaplicarAsync(c.Publicador, c[0]));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                desfechos.Count(d => d.Sucesso).Should().Be(1, motivo);
                desfechos.Single(d => !d.Sucesso).Codigo.Should().Be("rotulo.reaplicacao-invalida", motivo);
                var e = await LerAsync(c);
                e.Fluxos[c[0].FluxoId].TentativasDeRotulo.Should().Be(1, motivo);
                Acoes(e, c[0].FluxoId, TipoAcaoBot.Rotular).Should().Be(2, "a falha antiga fica no histórico e há uma Ação nova só");
            }
        }

        // ---------- (6) esteira-abrir do rotulo × webhook ----------

        // Sem barreira: o abrir do `rotulo` só lê (não muda Etapa, ocupação, Deploy nem Artefato), então não há gravação comum para segurar.
        [Fact, DisplayName("18 (6): esteira-abrir do rotulo e o webhook do mesmo rotulo largados juntos: abrir responde 200, rótulo gravado, Etapa e ocupação intactas")]
        public async Task AbrirDoRotuloContraWebhookE4b()
        {
            for (var rodada = 0; rodada < 5; rodada++)
            {
                var c = await CenaAsync(1);
                var pipelineDoRotulo = ProximaPipeline();
                await ConcluidoComRotuloAsync(c, c[0], falhou: false, pipelineDoRotulo);
                var antes = (await LerAsync(c)).Fluxos[c[0].FluxoId].Etapa(EtapaDoFluxo.Prd);

                Desfecho abrir = default!;
                var largada = new TaskCompletionSource();
                var webhook = Task.Run(async () => { await largada.Task; await WebhookAsync(c, pipelineDoRotulo, "success"); }, Ct);
                var abertura = Task.Run(async () => { await largada.Task; abrir = await AbrirRotuloAsync(c, c[0], pipelineDoRotulo, "1.0.0"); }, Ct);
                largada.SetResult();
                await Task.WhenAll(webhook, abertura);

                abrir.Excecao.Should().BeNull($"esteira-abrir nunca é 500: {abrir}");
                abrir.Sucesso.Should().BeTrue($"{abrir}");
                var e = await LerAsync(c);
                var f = e.Fluxos[c[0].FluxoId];
                f.RotuladoEm.Should().NotBeNull($"rodada {rodada}");
                var prd = f.Etapa(EtapaDoFluxo.Prd);
                (prd.Estado, prd.PipelineGitLabId, prd.ConfirmadaEm).Should().Be((antes.Estado, antes.PipelineGitLabId, antes.ConfirmadaEm));
                e.Ocupantes.Should().BeEmpty();
                Acoes(e, f.Id, TipoAcaoBot.Rotular).Should().Be(1, $"rodada {rodada}");
            }
        }

        // ---------- (7) reentrega da prd × pedido da Ação rotular ----------

        [Fact, DisplayName("18 (7): reentrega do webhook da prd (dois success simultâneos): uma Ação rotular e uma promoção, com o próximo número 1.1.0 uma vez só")]
        public async Task ReentregaDaPrdE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                foreach (var f in c.Fluxos) await ProntoParaProducaoAsync(c, f);
                (await ConfirmarAsync(c.Publicador, c[0])).Sucesso.Should().BeTrue();
                (await ConfirmarAsync(c.Publicador, c[1])).Sucesso.Should().BeTrue();
                var pipeline = ProximaPipeline();
                await PrdExecutandoAsync(c[0], pipeline);

                await CorrerSemResultadoAsync(() => WebhookAsync(c, pipeline, "success"), () => WebhookAsync(c, pipeline, "success"));
                await ReconciliarAsync();

                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}";
                InvarianteDeVersao(e, motivo);
                Acoes(e, c[0].FluxoId, TipoAcaoBot.Rotular).Should().Be(1, motivo);
                e.Ocupantes.Should().Equal(new[] { c[1].FluxoId }, motivo);
                e.Fluxos[c[1].FluxoId].Versao.Should().Be("1.1.0", motivo);
                Acoes(e, c[1].FluxoId, TipoAcaoBot.Promover).Should().Be(1, motivo);
            }
        }

        [Fact, DisplayName("18 (7): duas passadas da reconciliação ao mesmo tempo sobre a prd concluída presa: uma Ação rotular, uma promoção, números distintos")]
        public async Task DuasReconciliacoesE4b()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                foreach (var f in c.Fluxos) await ProntoParaProducaoAsync(c, f);
                (await ConfirmarAsync(c.Publicador, c[0])).Sucesso.Should().BeTrue();
                (await ConfirmarAsync(c.Publicador, c[1])).Sucesso.Should().BeTrue();
                await PrdExecutandoAsync(c[0], ProximaPipeline());
                await PrdConcluidaAsync(c[0]);

                await CorrerSemResultadoAsync(async () => await ReconciliarAsync(), async () => await ReconciliarAsync());
                await ReconciliarAsync();

                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}";
                InvarianteDeVersao(e, motivo);
                Acoes(e, c[0].FluxoId, TipoAcaoBot.Rotular).Should().Be(1, motivo);
                e.Ocupantes.Should().Equal(new[] { c[1].FluxoId }, motivo);
                e.Fluxos[c[1].FluxoId].Versao.Should().Be("1.1.0", motivo);
                Acoes(e, c[1].FluxoId, TipoAcaoBot.Promover).Should().Be(1, motivo);
            }
        }
    }
}
