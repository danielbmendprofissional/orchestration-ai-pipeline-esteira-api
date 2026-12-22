using System.Collections.Concurrent;
using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Liberacao;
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
    // E7b.4 (critério 15), PostgreSQL real e barreira: cada par de comandos concorrentes sobre a mesma Fatia aguardando (Liberar depois, Excluir, Desligar). As duas chamadas leem o estado, esperam uma pela
    // outra no primeiro SaveChanges com mudanças e só então gravam. Os handlers rodam por MediatR/DI sem HTTP: o 409 é o `TipoErro.Conflict` do Result
    // (a Api o traduz); exceção escapando do handler seria o 500 e reprova o teste. Webhook e leitor nunca devolvem erro: o perdedor é medido pelo estado final.
    [Trait("Fatia", "E7b")]
    [Collection("LeitorDeFlags")] // a conclusão das leituras varre todas as Ações ler-flags do banco: não roda em paralelo com o outro teste do leitor
    public sealed class AguardandoLiberacaoCorridasE7bTests : IAsyncLifetime, IClassFixture<BancoProprio>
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
        }

        private readonly InfraestruturaFixture _infra;
        private readonly BarreiraDeGravacao _barreira = new();
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly ConcurrentDictionary<long, string> _artefatos = new();
        private IHost _host = default!;

        public AguardandoLiberacaoCorridasE7bTests(BancoProprio banco) => _infra = banco.Infra;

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
                s.AddSingleton(Substitute.For<IPainelDeFatias>());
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

        private sealed class Cena
        {
            public Cenario Base = default!;
            public string Negocio1 = default!, Negocio2 = default!;
            public long ProjetoId => Base.Pipeline.Projeto.Id;
            public long AplicacaoId => Base.Id;
            public Guid EntregaPublicId => Base.Pipeline.Entrega.PublicId;
        }

        // Entrega publicada (prd concluida) com a Fatia B2 (com flag) no estado pedido e dois Aprovadores de negócio (que não abriram o Fluxo).
        // `estadoDoFlag` nulo = sem linha de flag (a Fatia ainda aguarda a decisão).
        private async Task<Cena> CenaAsync(EstadoLiberacao liberacao, EstadoDoFlag? estadoDoFlag)
        {
            var c = new Cena { Base = await new ExcecoesHttp(_infra).CriarAsync() };
            (c.Negocio1, c.Negocio2) = ($"sub-n1-{Guid.NewGuid():N}", $"sub-n2-{Guid.NewGuid():N}");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            foreach (var sub in new[] { c.Negocio1, c.Negocio2 })
            {
                ctx.Add(PapelAplicacaoEntity.Criar(c.AplicacaoId, sub, PapelAplicacao.AprovadorNegocio));
                ctx.Add(PessoaEntity.Criar(sub, "Negocio", $"{sub}@x.com", Agora));
            }
            ctx.Add(PessoaEntity.Criar(c.Base.Publicador, "Publicador", $"{c.Base.Publicador}@x.com", Agora));

            var lib = LiberacaoDaFatiaEntity.Criar(c.AplicacaoId, c.Base.Pipeline.Entrega.Id, "B2", semFlag: false, Agora);
            if (liberacao != EstadoLiberacao.Aguardando)
            {
                lib.Decidir("sub-0", "Outro", Agora).IsSuccess.Should().BeTrue();
                if (liberacao == EstadoLiberacao.Liberada) lib.MarcarLiberada(Agora).IsSuccess.Should().BeTrue();
                if (liberacao == EstadoLiberacao.FalhaAoLiberar) lib.MarcarFalhaAoLiberar().IsSuccess.Should().BeTrue();
            }
            ctx.Add(lib);
            ctx.Add(NotaDeEntregaEntity.Criar(c.Base.Pipeline.Fluxo.Id, "B2", "Titulo", "Texto", Agora).Value);
            if (estadoDoFlag is { } estado)
            {
                var flag = FlagDoAmbienteEntity.Criar(c.ProjetoId, "B2", true, "sub-0", Agora);
                if (estado == EstadoDoFlag.Aplicado) flag.MarcarAplicado(Agora);
                if (estado == EstadoDoFlag.Falhou) flag.MarcarFalhou(Agora);
                ctx.Add(flag);
            }

            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Base.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(ProximaPipeline(), Agora).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            await ctx.MarcarDecididaAsync(c.Base.Pipeline.Entrega.Id, Ct);
            return c;
        }

        // Ação em executando com a pipeline registrada (como o consumer a deixa), do tipo e das Fatias dados.
        private async Task<long> AcaoExecutandoAsync(Cena c, TipoAcaoBot tipo, string? comentario)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var pessoa = await ctx.Set<PessoaEntity>().SingleAsync(p => p.Sub == c.Negocio1, Ct);
            var acao = AcaoBotEntity.CriarDeFluxo(c.AplicacaoId, c.ProjetoId, c.Base.Pipeline.Fluxo.Id, tipo, AmbienteDeploy.Producao, 0, pessoa.Id, Agora, comentario).Value;
            acao.Iniciar(Agora).IsSuccess.Should().BeTrue();
            var pipeline = ProximaPipeline();
            acao.RegistrarPipeline(pipeline);
            ctx.Add(acao);
            await ctx.SaveChangesAsync(Ct);
            return pipeline;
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

        private Task<Desfecho> LiberarAsync(string sub, Cena c) => EnviarAsync(sub, new LiberarFatiasCommand(c.EntregaPublicId, ["B2"]));
        private Task<Desfecho> DesligarAsync(string sub, Cena c) => EnviarAsync(sub, new DesligarFlagCommand(c.Base.AplicacaoId, "B2", "O usuario reportou erro no pagamento"));
        private Task<Desfecho> ReaplicarAsync(string sub, Cena c) => EnviarAsync(sub, new ReaplicarFlagCommand(c.Base.AplicacaoId, "B2"));
        private Task<Desfecho> ReexecutarAsync(string sub, Cena c) => EnviarAsync(sub, new ReexecutarLiberacaoCommand(c.EntregaPublicId, "B2"));

        private async Task<Desfecho> WebhookAsync(Cena c, long pipeline, string status)
        {
            try
            {
                await using var escopo = _host.Services.CreateAsyncScope();
                var corpo = System.Text.Json.JsonSerializer.Serialize(new
                {
                    object_attributes = new { id = pipeline, status, @ref = "main", sha = Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha, finished_at = "2026-12-15 11:00:00 UTC" },
                    project = new { path_with_namespace = c.Base.Pipeline.Projeto.Caminho }
                });
                var r = await escopo.ServiceProvider.GetRequiredService<ITratadorDeWebhookGitLab>().TratarAsync("Pipeline Hook", corpo, Ct);
                return new Desfecho(r, null);
            }
            catch (Exception ex)
            {
                return new Desfecho(null, ex);
            }
        }

        private async Task<Desfecho> ConcluirLeituraAsync()
        {
            try
            {
                await using var escopo = _host.Services.CreateAsyncScope();
                await escopo.ServiceProvider.GetRequiredService<LeitorDeDivergenciaDeFlag>().ConcluirLeiturasAsync(Ct);
                return new Desfecho(Result.Sucesso(), null);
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

        // ---------- leitura do estado ----------

        private sealed record Estado(List<FlagDoAmbienteEntity> Flags, LiberacaoDaFatiaEntity Liberacao, List<AcaoBotEntity> Acoes, EntregaEntity Entrega, List<DivergenciaDeFlagEntity> Divergencias)
        {
            public int Acoes_(TipoAcaoBot tipo) => Acoes.Count(a => a.Tipo == tipo);
        }

        private async Task<Estado> LerAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return new Estado(
                await ctx.Set<FlagDoAmbienteEntity>().AsNoTracking().Where(f => f.ProjetoId == c.ProjetoId).ToListAsync(Ct),
                await ctx.Set<LiberacaoDaFatiaEntity>().AsNoTracking().SingleAsync(l => l.AplicacaoId == c.AplicacaoId && l.CodigoFatia == "B2", Ct),
                await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.AplicacaoId == c.AplicacaoId).OrderBy(a => a.Id).ToListAsync(Ct),
                await ctx.Set<EntregaEntity>().AsNoTracking().SingleAsync(e => e.Id == c.Base.Pipeline.Entrega.Id, Ct),
                await ctx.Set<DivergenciaDeFlagEntity>().AsNoTracking().Where(d => d.ProjetoId == c.ProjetoId).ToListAsync(Ct));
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

        // Nunca dois estados para o mesmo flag: uma linha só, em aplicando, e a Fatia coerente com o valor que o vencedor deixou (ligado: `seLigado`).
        private static void FlagCoerente(Estado e, string motivo, EstadoLiberacao seLigado = EstadoLiberacao.Liberando)
        {
            var flag = e.Flags.Should().ContainSingle(motivo).Subject;
            flag.Estado.Should().Be(EstadoDoFlag.Aplicando, motivo);
            e.Liberacao.Estado.Should().Be(flag.Ligado ? seLigado : EstadoLiberacao.Aguardando, $"Fatia e flag coerentes ({motivo})");
        }

        private const string MotivoDeExclusao = "Fatia substituída por outra abordagem";

        private Task<Desfecho> LiberarDepoisAsync(string sub, Cena c) => EnviarAsync(sub, new LiberarDepoisCommand(c.Base.AplicacaoId, "B2", null));
        private Task<Desfecho> ExcluirAsync(string sub, Cena c) => EnviarAsync(sub, new ExcluirFatiaCommand(c.Base.AplicacaoId, "B2", MotivoDeExclusao));

        [Fact, DisplayName("15: Excluir e Excluir na mesma Fatia: um aceito, o outro 409; uma só exclusão, sem flag nem Ação")]
        public async Task ExcluirContraExcluir()
        {
            for (var rodada = 0; rodada < 2; rodada++)
            {
                var c = await CenaAsync(EstadoLiberacao.Aguardando, estadoDoFlag: null);

                var desfechos = await CorrerAsync(() => ExcluirAsync(c.Negocio1, c), () => ExcluirAsync(c.Negocio2, c));

                UmAceitoUmRecusado(desfechos);
                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                var vencedor = desfechos[0].Sucesso ? c.Negocio1 : c.Negocio2;
                (e.Liberacao.Estado, e.Liberacao.ExcluidaPorSub).Should().Be((EstadoLiberacao.Excluida, vencedor), motivo);
                e.Flags.Should().BeEmpty(motivo);
                e.Acoes.Should().BeEmpty(motivo);
            }
        }

        [Fact, DisplayName("15: Liberar depois e Liberar depois na mesma Fatia: um aceito, o outro 409; um flag ligado, uma Ação AplicarFlags")]
        public async Task LiberarContraLiberar()
        {
            for (var rodada = 0; rodada < 2; rodada++)
            {
                var c = await CenaAsync(EstadoLiberacao.Aguardando, estadoDoFlag: null);

                var desfechos = await CorrerAsync(() => LiberarDepoisAsync(c.Negocio1, c), () => LiberarDepoisAsync(c.Negocio2, c));

                UmAceitoUmRecusado(desfechos);
                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                e.Flags.Should().ContainSingle(motivo).Which.Ligado.Should().BeTrue(motivo);
                e.Acoes_(TipoAcaoBot.AplicarFlags).Should().Be(1, motivo);
                e.Acoes_(TipoAcaoBot.Liberar).Should().Be(0, motivo);
                var vencedor = desfechos[0].Sucesso ? c.Negocio1 : c.Negocio2;
                (e.Liberacao.Estado, e.Liberacao.LiberadaDepois, e.Liberacao.DecididaPorSub).Should().Be((EstadoLiberacao.Liberando, true, vencedor), motivo);
            }
        }

        [Fact, DisplayName("15: Liberar depois e Excluir na mesma Fatia: um aceito, o outro 409; a Fatia fica num só estado coerente com o flag")]
        public async Task LiberarContraExcluir()
        {
            for (var rodada = 0; rodada < 2; rodada++)
            {
                var c = await CenaAsync(EstadoLiberacao.Aguardando, estadoDoFlag: null);

                var desfechos = await CorrerAsync(() => LiberarDepoisAsync(c.Negocio1, c), () => ExcluirAsync(c.Negocio2, c));

                UmAceitoUmRecusado(desfechos);
                var e = await LerAsync(c);
                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                if (desfechos[0].Sucesso)
                {
                    e.Liberacao.Estado.Should().Be(EstadoLiberacao.Liberando, motivo);
                    e.Flags.Should().ContainSingle(motivo).Which.Ligado.Should().BeTrue(motivo);
                    e.Acoes_(TipoAcaoBot.AplicarFlags).Should().Be(1, motivo);
                }
                else
                {
                    e.Liberacao.Estado.Should().Be(EstadoLiberacao.Excluida, motivo);
                    e.Flags.Should().BeEmpty(motivo);
                    e.Acoes.Should().BeEmpty(motivo);
                }
            }
        }

        // Desligar só vale com a Fatia liberada e Liberar depois só com ela aguardando: nenhuma leitura consistente deixa os dois passarem. As duas
        // chamadas partem juntas (sem barreira de gravação: a perdedora é recusada antes de gravar), e o banco termina com um só estado do flag.
        [Fact, DisplayName("15: Liberar depois e Desligar na mesma Fatia liberada: o Desligar vale e o Liberar é 409; um só estado do flag")]
        public async Task LiberarContraDesligar()
        {
            for (var rodada = 0; rodada < 2; rodada++)
            {
                var c = await CenaAsync(EstadoLiberacao.Liberada, EstadoDoFlag.Aplicado);

                var desfechos = await Task.WhenAll(
                    Task.Run(() => LiberarDepoisAsync(c.Negocio1, c), Ct),
                    Task.Run(() => DesligarAsync(c.Negocio2, c), Ct));

                var motivo = $"rodada {rodada}: {string.Join(" | ", desfechos.AsEnumerable())}";
                SemExcecao(desfechos);
                (desfechos[0].Sucesso, desfechos[1].Sucesso).Should().Be((false, true), motivo);
                var e = await LerAsync(c);
                var flag = e.Flags.Should().ContainSingle(motivo).Subject;
                (flag.Ligado, flag.Estado, e.Liberacao.Estado).Should().Be((false, EstadoDoFlag.Aplicando, EstadoLiberacao.Aguardando), motivo);
                e.Acoes_(TipoAcaoBot.AplicarFlags).Should().Be(1, motivo);
            }
        }
    }
}
