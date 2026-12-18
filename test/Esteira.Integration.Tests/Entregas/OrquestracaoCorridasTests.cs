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
    // E4.6 (critério 19), PostgreSQL real e barreira: as duas chamadas de cada par leem o estado, esperam uma pela outra e só então
    // gravam (a barreira fica no primeiro SaveChanges de cada DbContext, qualquer caminho: UnitOfWork ou repositório que grava direto).
    // Os handlers rodam por MediatR/DI no escopo de cada chamada, sem HTTP: o 409 é o `TipoErro.Conflict` do Result (a Api o traduz em 409);
    // exceção escapando do handler seria o 500 e reprova o teste.
    [Trait("Fatia", "E4")]
    public sealed class OrquestracaoCorridasTests : IAsyncLifetime
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static long _pipelineSeq = 9_000_000;
        private static long ProximaPipeline() => Interlocked.Increment(ref _pipelineSeq);

        private sealed class BarreiraDeGravacao : SaveChangesInterceptor
        {
            private volatile Barrier? _barreira;
            private readonly ConcurrentDictionary<Guid, bool> _jaEsperou = new();

            // Só as chamadas do par entram na barreira: o serviço de outbox do MassTransit também grava pelo EsteiraContext e não pode ocupar vaga.
            public static readonly AsyncLocal<bool> Participa = new();

            public void Armar(int participantes)
            {
                _jaEsperou.Clear();
                _semEncontro = 0;
                _falhas = 0;
                _barreira = new Barrier(participantes);
            }

            public void Desarmar() => _barreira = null;

            private int _semEncontro, _falhas;
            public int SemEncontro => _semEncontro;
            // Gravações que o banco recusou (índice único ou token): prova de que a corrida de fato bateu no banco.
            public int Falhas => _falhas;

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
        }

        private readonly InfraestruturaFixture _infra;
        private readonly BarreiraDeGravacao _barreira = new();
        private IHost _host = default!;

        public OrquestracaoCorridasTests(InfraestruturaFixture infra) => _infra = infra;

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
            public string Aprovador = default!, Aprovador2 = default!, Publicador = default!;
            public List<Alvo> Fluxos = [];
            public long ProjetoId => Pipeline.Projeto.Id;
            public Alvo this[int i] => Fluxos[i];
        }

        private async Task<Cena> CenaAsync(int fluxos)
        {
            var c = new Cena { Pipeline = await CenarioDePipeline.CriarAsync(_infra) };
            c.Aprovador = $"sub-a-{Guid.NewGuid():N}";
            c.Aprovador2 = $"sub-a2-{Guid.NewGuid():N}";
            c.Publicador = $"sub-p-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var aplicacaoId = c.Pipeline.Aplicacao.Id;
            foreach (var (sub, papel) in new[] { (c.Aprovador, PapelAplicacao.AprovadorTecnico), (c.Aprovador2, PapelAplicacao.AprovadorTecnico), (c.Publicador, PapelAplicacao.Publicador) })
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

        // qa executando -> aguardando-aprovacao (o que o webhook deixa).
        private async Task QaAguardandoAsync(Alvo alvo)
        {
            var (fluxo, ctx) = await CarregarAsync(alvo);
            await using (ctx)
            {
                fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
                qa.IniciarExecucao(ProximaPipeline(), Hora(0)).IsSuccess.Should().BeTrue();
                qa.AplicarStatusDaPipeline("success", Hora(1)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
        }

        // hml executando -> aguardando-aprovacao (qa já concluído pela decisão).
        private async Task HmlAguardandoAsync(Alvo alvo)
        {
            var (fluxo, ctx) = await CarregarAsync(alvo);
            await using (ctx)
            {
                var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
                hml.IniciarExecucao(ProximaPipeline(), Hora(5)).IsSuccess.Should().BeTrue();
                hml.AplicarStatusDaPipeline("success", Hora(6)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
        }

        // qa e hml aprovados, prd aguardando-aprovacao (a vez do Publicador), sem passar pelo orquestrador.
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

        private Task<Desfecho> AprovarAsync(string sub, Alvo a, string etapa) => EnviarAsync(sub, new AprovarEtapaCommand(a.EntregaPublicId, a.FluxoPublicId, etapa, null));
        private Task<Desfecho> ReprovarAsync(string sub, Alvo a, string etapa) => EnviarAsync(sub, new ReprovarEtapaCommand(a.EntregaPublicId, a.FluxoPublicId, etapa, "Motivo da reprovação de teste"));
        private Task<Desfecho> ConfirmarAsync(string sub, Alvo a) => EnviarAsync(sub, new ConfirmarProducaoCommand(a.EntregaPublicId, a.FluxoPublicId, null));
        private Task<Desfecho> SubstituirAsync(string sub, Alvo a) => EnviarAsync(sub, new SubstituirFluxoCommand(a.EntregaPublicId, a.FluxoPublicId, "Motivo da corrida"));

        private async Task<Desfecho> AbrirAsync(Cena c, Alvo a, string process, string env, long pipeline)
        {
            try
            {
                await using var escopo = _host.Services.CreateAsyncScope();
                var r = await escopo.ServiceProvider.GetRequiredService<IAbrirPipeline>().ExecutarAsync(
                    new AbrirPipelineEntrada(process, env, a.EntregaPublicId, a.FluxoPublicId, CenarioDePipeline.Sha, c.Pipeline.Caminho,
                        pipeline.ToString(), null, null, null, false), Ct);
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

        // As chamadas largam juntas e se encontram na barreira de gravação.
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

        private sealed record Estado(
            List<long> Ocupantes, List<long> Fila, List<(long FluxoId, TipoAcaoBot Tipo, AmbienteDeploy? Ambiente, string Chave)> Acoes, Dictionary<long, FluxoEntity> Fluxos);

        private async Task<Estado> LerAsync(Cena c, AmbienteDeploy ambiente)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var ids = c.Fluxos.Select(f => f.FluxoId).ToList();
            var ocupantes = await ctx.Set<OcupacaoAmbienteEntity>().AsNoTracking().Where(o => o.ProjetoId == c.ProjetoId && o.Ambiente == ambiente).Select(o => o.FluxoId).ToListAsync(Ct);
            var fila = await ctx.Set<FilaAmbienteEntity>().AsNoTracking().Where(f => f.ProjetoId == c.ProjetoId && f.Ambiente == ambiente).OrderBy(f => f.Id).Select(f => f.FluxoId).ToListAsync(Ct);
            var acoes = (await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.FluxoId != null && ids.Contains(a.FluxoId.Value)).ToListAsync(Ct))
                .Select(a => (a.FluxoId!.Value, a.Tipo, a.Ambiente, a.ChaveIdempotencia)).ToList();
            var fluxos = await ctx.Set<FluxoEntity>().AsNoTracking().Include(f => f.Etapas).Where(f => ids.Contains(f.Id)).ToDictionaryAsync(f => f.Id, Ct);
            return new Estado(ocupantes, fila, acoes, fluxos);
        }

        // Prova de que a corrida bateu no banco: o perdedor recebeu 409, ou a gravação foi recusada (índice único: o contador do interceptor).
        // Perder por token de concorrência não passa pelo evento de falha do EF, por isso o 409 do perdedor também vale.
        private void HouvePerdedor(Desfecho[] desfechos)
            => (_barreira.Falhas >= 1 || desfechos.Any(d => !d.Sucesso)).Should().BeTrue("a corrida tem de ter perdido no banco, senão o teste não provou nada");

        private static void SemExcecao(Desfecho[] desfechos)
        {
            foreach (var d in desfechos)
                d.Excecao.Should().BeNull($"nenhuma corrida pode virar 500: {d}");
            foreach (var d in desfechos)
                (d.Sucesso || d.Conflito).Should().BeTrue($"o perdedor responde 409 (erro de negócio): {d}");
        }

        // Invariantes comuns da ocupação: no máximo um ocupante; ninguém duas vezes na fila nem na fila e ocupando; Ação de promoção uma por Fluxo.
        private static void InvarianteDeOcupacao(Estado e, Cena c, AmbienteDeploy ambiente, TipoAcaoBot tipo = TipoAcaoBot.Promover)
        {
            e.Ocupantes.Count.Should().BeLessThanOrEqualTo(1, "no máximo um ocupante por Projeto×Ambiente");
            e.Fila.Should().OnlyHaveUniqueItems("ninguém entra duas vezes na fila");
            e.Fila.Intersect(e.Ocupantes).Should().BeEmpty("quem ocupa não espera na fila");
            foreach (var f in c.Fluxos)
                e.Acoes.Count(a => a.FluxoId == f.FluxoId && a.Tipo == tipo && a.Ambiente == ambiente).Should().BeLessThanOrEqualTo(1, $"Ação duplicada para o Fluxo {f.FluxoId}");
        }

        private static bool Reservado(Estado e, long fluxoId, TipoAcaoBot tipo, AmbienteDeploy ambiente)
            => e.Ocupantes.Contains(fluxoId) && e.Acoes.Count(a => a.FluxoId == fluxoId && a.Tipo == tipo && a.Ambiente == ambiente) == 1;

        // ---------- (a) dois Fluxos reservando o mesmo Ambiente ----------

        [Theory, DisplayName("19 (a): dois Fluxos reservam o mesmo Ambiente ao mesmo tempo: um ocupa, o outro entra na fila, ninguém se perde")]
        [InlineData(AmbienteDeploy.Hml)]
        [InlineData(AmbienteDeploy.Producao)]
        public async Task DoisFluxosReservandoOMesmoAmbiente(AmbienteDeploy ambiente)
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                foreach (var f in c.Fluxos)
                {
                    if (ambiente == AmbienteDeploy.Hml) await QaAguardandoAsync(f);
                    else await ProntoParaProducaoAsync(c, f);
                }

                var desfechos = await CorrerAsync(
                    () => ambiente == AmbienteDeploy.Hml ? AprovarAsync(c.Aprovador, c[0], "qa") : ConfirmarAsync(c.Publicador, c[0]),
                    () => ambiente == AmbienteDeploy.Hml ? AprovarAsync(c.Aprovador2, c[1], "qa") : ConfirmarAsync(c.Publicador, c[1]));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var e = await LerAsync(c, ambiente);
                InvarianteDeOcupacao(e, c, ambiente);
                e.Ocupantes.Should().ContainSingle($"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}");
                desfechos.Count(d => d.Sucesso).Should().BeGreaterThanOrEqualTo(1, $"rodada {rodada}");
                // Nenhum Fluxo perdido: quem decidiu com sucesso ocupa ou espera; quem recebeu 409 não deixou rastro.
                for (var i = 0; i < 2; i++)
                {
                    var dono = e.Ocupantes.Contains(c[i].FluxoId);
                    var espera = e.Fila.Contains(c[i].FluxoId);
                    if (desfechos[i].Sucesso)
                        (dono || espera).Should().BeTrue($"rodada {rodada}: o Fluxo {i} foi aceito e precisa ocupar ou esperar");
                    else
                        (dono || espera).Should().BeFalse($"rodada {rodada}: o Fluxo {i} foi recusado e não pode ter rastro");
                    if (dono)
                        Reservado(e, c[i].FluxoId, TipoAcaoBot.Promover, ambiente).Should().BeTrue($"rodada {rodada}: o ocupante tem exatamente uma Ação promover");
                    if (espera)
                        e.Acoes.Count(a => a.FluxoId == c[i].FluxoId && a.Tipo == TipoAcaoBot.Promover && a.Ambiente == ambiente).Should().Be(0, "quem espera não tem Ação");
                }
            }
        }

        // ---------- (b) duas liberações ----------

        // O ocupa o hml (qa aprovado pela decisão), F2 espera na fila; hml de O aguardando-aprovacao.
        private async Task<Cena> OcupanteNoHmlComUmaNaFilaAsync()
        {
            var c = await CenaAsync(2);
            foreach (var f in c.Fluxos) await QaAguardandoAsync(f);
            (await AprovarAsync(c.Aprovador, c[0], "qa")).Sucesso.Should().BeTrue();
            (await AprovarAsync(c.Aprovador, c[1], "qa")).Sucesso.Should().BeTrue();
            await HmlAguardandoAsync(c[0]);
            var e = await LerAsync(c, AmbienteDeploy.Hml);
            e.Ocupantes.Should().Equal(c[0].FluxoId);
            e.Fila.Should().Equal(c[1].FluxoId);
            return c;
        }

        [Fact, DisplayName("19 (b): duas liberações do hml (duas reprovações do mesmo ocupante) promovem o primeiro da fila uma vez só; a perdedora recebe 409")]
        public async Task DuasLiberacoesDoHml()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await OcupanteNoHmlComUmaNaFilaAsync();

                var desfechos = await CorrerAsync(() => ReprovarAsync(c.Aprovador, c[0], "hml"), () => ReprovarAsync(c.Aprovador2, c[0], "hml"));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                desfechos.Count(d => d.Sucesso).Should().Be(1, $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}");
                var e = await LerAsync(c, AmbienteDeploy.Hml);
                InvarianteDeOcupacao(e, c, AmbienteDeploy.Hml);
                e.Ocupantes.Should().Equal(c[1].FluxoId);
                e.Fila.Should().BeEmpty();
                Reservado(e, c[1].FluxoId, TipoAcaoBot.Promover, AmbienteDeploy.Hml).Should().BeTrue();
            }
        }

        [Fact, DisplayName("19 (b): dois webhooks do mesmo success da prd soltam a produção uma vez e promovem o primeiro da fila uma vez")]
        public async Task DuasLiberacoesDaProducao()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                foreach (var f in c.Fluxos) await ProntoParaProducaoAsync(c, f);
                (await ConfirmarAsync(c.Publicador, c[0])).Sucesso.Should().BeTrue();
                (await ConfirmarAsync(c.Publicador, c[1])).Sucesso.Should().BeTrue();
                var pipeline = ProximaPipeline();
                await PrdExecutandoAsync(c[0], pipeline);
                (await LerAsync(c, AmbienteDeploy.Producao)).Ocupantes.Should().Equal(c[0].FluxoId);

                await CorrerSemResultadoAsync(() => WebhookAsync(c, pipeline, "success"), () => WebhookAsync(c, pipeline, "success"));

                var e = await LerAsync(c, AmbienteDeploy.Producao);
                InvarianteDeOcupacao(e, c, AmbienteDeploy.Producao);
                e.Ocupantes.Should().Equal(new[] { c[1].FluxoId }, $"rodada {rodada}: o primeiro da fila ocupa a produção");
                e.Fila.Should().BeEmpty($"rodada {rodada}");
                Reservado(e, c[1].FluxoId, TipoAcaoBot.Promover, AmbienteDeploy.Producao).Should().BeTrue($"rodada {rodada}");
                e.Fluxos[c[0].FluxoId].Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);
            }
        }

        // ---------- (c) Substituir × liberação ----------

        [Fact, DisplayName("19 (c): Substituir e a liberação normal do hml (reprovar o ocupante) ao mesmo tempo: o da fila ocupa uma vez, a outra chamada recebe 409")]
        public async Task SubstituirContraLiberacao()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await OcupanteNoHmlComUmaNaFilaAsync();

                var desfechos = await CorrerAsync(() => SubstituirAsync(c.Publicador, c[1]), () => ReprovarAsync(c.Aprovador, c[0], "hml"));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                desfechos.Count(d => d.Sucesso).Should().Be(1, $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}");
                var e = await LerAsync(c, AmbienteDeploy.Hml);
                InvarianteDeOcupacao(e, c, AmbienteDeploy.Hml);
                e.Ocupantes.Should().Equal(new[] { c[1].FluxoId }, $"rodada {rodada}");
                e.Fila.Should().BeEmpty();
                Reservado(e, c[1].FluxoId, TipoAcaoBot.Promover, AmbienteDeploy.Hml).Should().BeTrue();
                // O ocupante antigo fica Superado só se o Substituir ganhou.
                e.Fluxos[c[0].FluxoId].Superado.Should().Be(desfechos[0].Sucesso, $"rodada {rodada}");
            }
        }

        // ---------- (d) dois Fluxos novos no qa ----------

        [Fact, DisplayName("19 (d): dois Fluxos novos chegam ao qa juntos: o de maior Id nunca é Superado, o mais velho é Superado uma vez só, sem Ação duplicada")]
        public async Task DoisFluxosNovosNoQa()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(3);
                await QaAguardandoAsync(c[0]);
                foreach (var f in c.Fluxos.Skip(1))
                {
                    var (fluxo, ctx) = await CarregarAsync(f);
                    await using (ctx) { fluxo.RegistrarSha(CenarioDePipeline.Sha); await ctx.SaveChangesAsync(Ct); }
                }

                var desfechos = await CorrerAsync(
                    () => AbrirAsync(c, c[1], "fluxo", "qa", ProximaPipeline()), () => AbrirAsync(c, c[2], "fluxo", "qa", ProximaPipeline()));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var e = await LerAsync(c, AmbienteDeploy.Qa);
                e.Fluxos[c[2].FluxoId].Superado.Should().BeFalse($"rodada {rodada}: o de maior Id vence");
                e.Fluxos[c[0].FluxoId].Superado.Should().BeTrue($"rodada {rodada}: o mais velho é Superado: {string.Join(" | ", desfechos.AsEnumerable())}");
                e.Acoes.Count(a => a.FluxoId == c[0].FluxoId && a.Tipo == TipoAcaoBot.CancelarPipeline).Should().Be(1, "uma só Ação cancelar-pipeline");
                if (desfechos[1].Sucesso && desfechos[0].Sucesso)
                    e.Fluxos[c[1].FluxoId].Superado.Should().BeTrue($"rodada {rodada}: com as duas aceitas, o do meio é Superado pelo maior");
                if (e.Fluxos[c[1].FluxoId].Superado)
                    e.Fluxos[c[1].FluxoId].SuperadoPorFluxoId.Should().Be(c[2].FluxoId);

                // Quem recebeu 409 pode tentar de novo: ao final o Fluxo de maior Id é o único vivo do Projeto.
                if (!desfechos[0].Sucesso)
                    (await AbrirAsync(c, c[2], "fluxo", "qa", ProximaPipeline())).Sucesso.Should().BeTrue("a nova tentativa do 409 passa");
                if (!desfechos[1].Sucesso && !(await LerAsync(c, AmbienteDeploy.Qa)).Fluxos[c[1].FluxoId].Superado)
                    (await AbrirAsync(c, c[1], "fluxo", "qa", ProximaPipeline())).Excecao.Should().BeNull();
                var final = await LerAsync(c, AmbienteDeploy.Qa);
                final.Fluxos[c[2].FluxoId].Superado.Should().BeFalse();
                final.Fluxos[c[0].FluxoId].Superado.Should().BeTrue();
            }
        }

        // E4 review (3): a Entrega antiga tem um Fluxo por Projeto (api e frontend); o qa de cada Projeto novo supera o Fluxo dele. Cada
        // chamada vê o Fluxo do outro Projeto ainda vivo; sem tocar a Entrega, nenhuma a encerra e ela ficaria Aberta com tudo Superado.
        [Fact, DisplayName("review E4 (3): esteira-abrir do qa de api e de frontend ao mesmo tempo superam os dois Fluxos da mesma Entrega antiga: ela termina Encerrada")]
        public async Task EntregaAntigaComDoisProjetosTerminaEncerrada()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(1);
                var aplicacao = c.Pipeline.Aplicacao;
                ProjetoEntity api = c.Pipeline.Projeto, frontend;
                long antigaId;
                Alvo novoApi, novoFront;
                var antigaFluxos = new List<long>();
                await using (var ctx = ContextoDoCadastro.Novo(_infra))
                {
                    frontend = ProjetoEntity.Criar(aplicacao.Id, ContextoDoCadastro.IdUnico(), $"grupo/front-{Guid.NewGuid():N}", "front", Stack.Dotnet);
                    ctx.Add(frontend);
                    await ctx.SaveChangesAsync(Ct);
                    ctx.Add(AmbienteProjetoEntity.Criar(frontend.Id, AmbienteDeploy.Qa).Value);
                    ctx.Add(AmbienteProjetoEntity.Criar(frontend.Id, AmbienteDeploy.Hml, true).Value);
                    ctx.Add(AmbienteProjetoEntity.Criar(frontend.Id, AmbienteDeploy.Producao).Value);
                    await ctx.SaveChangesAsync(Ct);

                    var repo = new EntregaRepositorio(ctx);
                    var fatias = new[] { new FatiaDaEntrega("B2", true) };
                    var antiga = EntregaEntity.Abrir(aplicacao, c.Pipeline.Pessoa,
                        [new FluxoDaEntrega(api, true, TipoMudanca.Minor, fatias), new FluxoDaEntrega(frontend, true, TipoMudanca.Minor, fatias)], CenarioDeEntrega.T0).Value;
                    var entregaApi = EntregaEntity.Abrir(aplicacao, c.Pipeline.Pessoa, [new FluxoDaEntrega(api, true, TipoMudanca.Minor, fatias)], CenarioDeEntrega.T0).Value;
                    var entregaFront = EntregaEntity.Abrir(aplicacao, c.Pipeline.Pessoa, [new FluxoDaEntrega(frontend, true, TipoMudanca.Minor, fatias)], CenarioDeEntrega.T0).Value;
                    foreach (var e in new[] { antiga, entregaApi, entregaFront })
                    {
                        await repo.AdicionarAsync(e, Ct);
                        await ctx.SaveChangesAsync(Ct);
                    }

                    antigaId = antiga.Id;
                    antigaFluxos.AddRange(antiga.Fluxos.Select(f => f.Id));
                    novoApi = new Alvo(entregaApi.PublicId, entregaApi.Fluxos[0].PublicId, entregaApi.Fluxos[0].Id);
                    novoFront = new Alvo(entregaFront.PublicId, entregaFront.Fluxos[0].PublicId, entregaFront.Fluxos[0].Id);
                    entregaApi.Fluxos[0].RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                    entregaFront.Fluxos[0].RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                    await ctx.SaveChangesAsync(Ct);
                }

                Task<Desfecho> Abrir(Alvo a, string caminho) => AbrirNoCaminhoAsync(caminho, a, ProximaPipeline());
                var desfechos = await CorrerAsync(() => Abrir(novoApi, api.Caminho), () => Abrir(novoFront, frontend.Caminho));

                SemExcecao(desfechos);
                // Quem recebeu 409 tenta de novo: ao final os dois Projetos novos foram abertos.
                if (!desfechos[0].Sucesso) (await Abrir(novoApi, api.Caminho)).Sucesso.Should().BeTrue("a nova tentativa do 409 passa");
                if (!desfechos[1].Sucesso) (await Abrir(novoFront, frontend.Caminho)).Sucesso.Should().BeTrue("a nova tentativa do 409 passa");

                await using var leitura = ContextoDoCadastro.Novo(_infra);
                var fluxos = await leitura.Set<FluxoEntity>().AsNoTracking().Where(f => antigaFluxos.Contains(f.Id)).ToListAsync(Ct);
                fluxos.Should().OnlyContain(f => f.Superado, $"rodada {rodada}: cada Projeto novo superou o Fluxo dele");
                var situacao = await leitura.Set<EntregaEntity>().AsNoTracking().Where(e => e.Id == antigaId).Select(e => e.Situacao).SingleAsync(Ct);
                situacao.Should().Be(SituacaoEntrega.Encerrada, $"rodada {rodada}: todos os Fluxos Superados encerram a Entrega, mesmo com as duas chamadas simultâneas");
            }
        }

        private async Task<Desfecho> AbrirNoCaminhoAsync(string caminho, Alvo a, long pipeline)
        {
            try
            {
                await using var escopo = _host.Services.CreateAsyncScope();
                var r = await escopo.ServiceProvider.GetRequiredService<IAbrirPipeline>().ExecutarAsync(
                    new AbrirPipelineEntrada("fluxo", "qa", a.EntregaPublicId, a.FluxoPublicId, CenarioDePipeline.Sha, caminho, pipeline.ToString(), null, null, null, false), Ct);
                return new Desfecho(r, null);
            }
            catch (Exception ex)
            {
                return new Desfecho(null, ex);
            }
        }

        // ---------- (e) Superado × decisão da Etapa ----------

        [Fact, DisplayName("19 (e): Fluxo novo no qa (Superado) e aprovação do qa do Fluxo mais velho ao mesmo tempo: nunca Superado com o qa aprovado e o hml reservado")]
        public async Task SuperadoContraDecisaoDaEtapa()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                await QaAguardandoAsync(c[0]);
                var (novo, ctx) = await CarregarAsync(c[1]);
                await using (ctx) { novo.RegistrarSha(CenarioDePipeline.Sha); await ctx.SaveChangesAsync(Ct); }

                var desfechos = await CorrerAsync(
                    () => AbrirAsync(c, c[1], "fluxo", "qa", ProximaPipeline()), () => AprovarAsync(c.Aprovador, c[0], "qa"));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var e = await LerAsync(c, AmbienteDeploy.Hml);
                var velho = e.Fluxos[c[0].FluxoId];
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                InvarianteDeOcupacao(e, c, AmbienteDeploy.Hml);
                if (velho.Superado)
                {
                    velho.Etapa(EtapaDoFluxo.Qa).Estado.Should().NotBe(EstadoEtapa.Concluido, $"Superado não pode ter o qa aprovado ({motivo})");
                    e.Ocupantes.Should().NotContain(c[0].FluxoId, $"Superado não ocupa o hml ({motivo})");
                    e.Fila.Should().NotContain(c[0].FluxoId, $"Superado não espera na fila ({motivo})");
                    desfechos[1].Sucesso.Should().BeFalse($"a aprovação perdedora recebe 409 ({motivo})");
                    e.Acoes.Count(a => a.FluxoId == c[0].FluxoId && a.Tipo == TipoAcaoBot.CancelarPipeline).Should().Be(1, motivo);
                }
                else
                {
                    desfechos[1].Sucesso.Should().BeTrue($"sem Superado a aprovação passou ({motivo})");
                    Reservado(e, c[0].FluxoId, TipoAcaoBot.Promover, AmbienteDeploy.Hml).Should().BeTrue(motivo);
                    e.Acoes.Count(a => a.FluxoId == c[0].FluxoId && a.Tipo == TipoAcaoBot.CancelarPipeline).Should().Be(0, motivo);
                }
            }
        }

        [Fact, DisplayName("19 (e): Fluxo novo no qa (Superado) e Atalho do Fluxo mais velho ao mesmo tempo: nunca Superado com qa e hml pulados")]
        public async Task SuperadoContraAtalho()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                await QaAguardandoAsync(c[0]);
                var (novo, ctx) = await CarregarAsync(c[1]);
                await using (ctx) { novo.RegistrarSha(CenarioDePipeline.Sha); await ctx.SaveChangesAsync(Ct); }

                var desfechos = await CorrerAsync(
                    () => AbrirAsync(c, c[1], "fluxo", "qa", ProximaPipeline()),
                    () => EnviarAsync(c.Publicador, new UsarAtalhoCommand(c[0].EntregaPublicId, c[0].FluxoPublicId, "Chefia", "Atalho de teste da corrida", false, null)));

                SemExcecao(desfechos);
                HouvePerdedor(desfechos);
                var e = await LerAsync(c, AmbienteDeploy.Hml);
                var velho = e.Fluxos[c[0].FluxoId];
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                if (velho.Superado)
                {
                    velho.Etapa(EtapaDoFluxo.Qa).Estado.Should().NotBe(EstadoEtapa.Pulada, $"Superado não pode ter o Atalho aplicado ({motivo})");
                    velho.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.NaoIniciado, motivo);
                    desfechos[1].Sucesso.Should().BeFalse(motivo);
                }
                else
                {
                    velho.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Pulada, motivo);
                    desfechos[1].Sucesso.Should().BeTrue(motivo);
                }
            }
        }

        // ---------- Reexecutar ----------

        [Fact, DisplayName("19: duplo clique no Reexecutar (duas pessoas, mesma Etapa que falhou): uma tentativa e uma Ação; a segunda recebe 409")]
        public async Task ReexecutarDuasVezes()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(1);
                var (fluxo, ctx) = await CarregarAsync(c[0]);
                await using (ctx)
                {
                    fluxo.RegistrarSha(CenarioDePipeline.Sha);
                    var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
                    qa.IniciarExecucao(ProximaPipeline(), Hora(0)).IsSuccess.Should().BeTrue();
                    qa.AplicarStatusDaPipeline("failed", Hora(1)).IsSuccess.Should().BeTrue();
                    await ctx.SaveChangesAsync(Ct);
                }

                var desfechos = await CorrerAsync(
                    () => EnviarAsync(c.Aprovador, new ReexecutarEtapaCommand(c[0].EntregaPublicId, c[0].FluxoPublicId, "qa")),
                    () => EnviarAsync(c.Aprovador2, new ReexecutarEtapaCommand(c[0].EntregaPublicId, c[0].FluxoPublicId, "qa")));

                SemExcecao(desfechos);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                desfechos.Count(d => d.Sucesso).Should().Be(1, motivo);
                var e = await LerAsync(c, AmbienteDeploy.Qa);
                e.Fluxos[c[0].FluxoId].Etapa(EtapaDoFluxo.Qa).TentativasDeDisparo.Should().Be(1, motivo);
                e.Acoes.Count(a => a.FluxoId == c[0].FluxoId && a.Tipo == TipoAcaoBot.Reexecutar).Should().Be(1, motivo);
            }
        }

        // ---------- (f) esteira-abrir × webhook ----------

        [Fact, DisplayName("19 (f): esteira-abrir do qa de um Fluxo novo (que supera o mais velho) e o webhook da pipeline do mais velho ao mesmo tempo: sem 500, o mais velho termina Superado, uma Ação")]
        public async Task AbrirDoQaContraWebhookDoFluxoSuperado()
        {
            for (var rodada = 0; rodada < 3; rodada++)
            {
                var c = await CenaAsync(2);
                var pipelineVelha = ProximaPipeline();
                var (velho, ctxVelho) = await CarregarAsync(c[0]);
                await using (ctxVelho)
                {
                    velho.RegistrarSha(CenarioDePipeline.Sha);
                    velho.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(pipelineVelha, Hora(0)).IsSuccess.Should().BeTrue();
                    await ctxVelho.SaveChangesAsync(Ct);
                }
                var (novo, ctxNovo) = await CarregarAsync(c[1]);
                await using (ctxNovo) { novo.RegistrarSha(CenarioDePipeline.Sha); await ctxNovo.SaveChangesAsync(Ct); }

                Desfecho abrir = default!;
                await CorrerSemResultadoAsync(
                    () => WebhookAsync(c, pipelineVelha, "success"),
                    async () => abrir = await AbrirAsync(c, c[1], "fluxo", "qa", ProximaPipeline()));

                abrir.Excecao.Should().BeNull($"esteira-abrir nunca é 500: {abrir}");
                (abrir.Sucesso || abrir.Conflito).Should().BeTrue($"{abrir}");
                if (!abrir.Sucesso)
                    (await AbrirAsync(c, c[1], "fluxo", "qa", ProximaPipeline())).Sucesso.Should().BeTrue("a nova tentativa do 409 passa");

                var e = await LerAsync(c, AmbienteDeploy.Qa);
                e.Fluxos[c[0].FluxoId].Superado.Should().BeTrue($"rodada {rodada}: {abrir}");
                e.Fluxos[c[1].FluxoId].Superado.Should().BeFalse();
                e.Fluxos[c[1].FluxoId].Sha.Should().Be(CenarioDePipeline.Sha);
                e.Acoes.Count(a => a.FluxoId == c[0].FluxoId && a.Tipo == TipoAcaoBot.CancelarPipeline).Should().Be(1, "uma só Ação cancelar-pipeline");
            }
        }

        // Sem barreira: o abrir da promoção do primeiro da fila só lê o ocupante (ambiente.ocupado) ou encontra a reserva do próprio Fluxo,
        // então não há um ponto de gravação comum para segurar as duas. As duas largam juntas e o resultado tem de ser o mesmo nos dois sentidos.
        [Fact, DisplayName("19 (f): esteira-abrir da promoção do primeiro da fila e o webhook que solta a produção, largados juntos: a produção termina com ele, uma Ação, sem 500")]
        public async Task AbrirDaPromocaoContraWebhookQueSolta()
        {
            for (var rodada = 0; rodada < 5; rodada++)
            {
                var c = await CenaAsync(2);
                foreach (var f in c.Fluxos) await ProntoParaProducaoAsync(c, f);
                (await ConfirmarAsync(c.Publicador, c[0])).Sucesso.Should().BeTrue();
                (await ConfirmarAsync(c.Publicador, c[1])).Sucesso.Should().BeTrue();
                var pipelineDoOcupante = ProximaPipeline();
                await PrdExecutandoAsync(c[0], pipelineDoOcupante);

                Desfecho abrir = default!;
                var largada = new TaskCompletionSource();
                var webhook = Task.Run(async () => { await largada.Task; await WebhookAsync(c, pipelineDoOcupante, "success"); }, Ct);
                var promocao = Task.Run(async () => { await largada.Task; abrir = await AbrirAsync(c, c[1], "promocao", "production", ProximaPipeline()); }, Ct);
                largada.SetResult();
                await Task.WhenAll(webhook, promocao);

                abrir.Excecao.Should().BeNull($"esteira-abrir nunca é 500: {abrir}");
                (abrir.Sucesso || abrir.Conflito).Should().BeTrue($"{abrir}");
                var e = await LerAsync(c, AmbienteDeploy.Producao);
                InvarianteDeOcupacao(e, c, AmbienteDeploy.Producao);
                e.Ocupantes.Should().Equal(new[] { c[1].FluxoId }, $"rodada {rodada}: {abrir}");
                e.Fila.Should().BeEmpty($"rodada {rodada}");
                Reservado(e, c[1].FluxoId, TipoAcaoBot.Promover, AmbienteDeploy.Producao).Should().BeTrue($"rodada {rodada}");
                e.Fluxos[c[0].FluxoId].Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido, $"rodada {rodada}");
            }
        }
    }
}
