using System.Collections.Concurrent;
using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Entregas;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.5 (critérios 18 e 19), PostgreSQL e RabbitMQ reais: o leitor pede a Ação `ler-flags`, o consumer cria a pipeline `flag` (GitLab falso),
    // o leitor baixa o flags-real.json (falso), abre a divergência, resolve quando volta a bater e, sem artefato, só marca a leitura incompleta.
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // E7.6: a conclusão das leituras varre todas as Ações ler-flags do banco; não roda em paralelo com LiberacaoCorridasE7Tests
    public sealed class LeitorDeDivergenciaDeFlagE7Tests : IClassFixture<ApiDeTeste>, IClassFixture<BancoProprio>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _api;
        // Conteúdo do flags-real.json por pipeline; pipeline sem entrada = job sem artefato.
        private readonly ConcurrentDictionary<long, string> _artefatos = new();

        public LeitorDeDivergenciaDeFlagE7Tests(ApiDeTeste api, BancoProprio banco)
        {
            _infra = banco.Infra;
            GitLabDaLiberacaoFalso.Configurar(_gitlab);
            _gitlab.ObterPipelineAsync(default!, default, default, default)
                .ReturnsForAnyArgs(c => Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(c.ArgAt<long>(2), "success")));
            _gitlab.ListarJobsDaPipelineAsync(default!, default, default, default)
                .ReturnsForAnyArgs(c => Result<IReadOnlyList<JobGitLabDto>>.Sucesso([new JobGitLabDto(c.ArgAt<long>(2) * 10, "flag", "success")]));
            _gitlab.ObterArtefatoDoJobAsync(default!, default, default, default!, default).ReturnsForAnyArgs(c =>
                _artefatos.TryGetValue(c.ArgAt<long>(2) / 10, out var json)
                    ? Result<string>.Sucesso(json)
                    : Result<string>.Falha(new Erro("gitlab.artefato-ausente", "sem artefato", TipoErro.NotFound)));
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:E1b", "true");
                b.UseSetting("Features:E3", "true");
                b.UseSetting("Features:E4", "true");
                b.UseSetting("Features:E7", "true");
                // Banco próprio: o teste confere a tentativa das leituras e responde pelo artefato; o leitor de outro host não pode pedir nem concluir.
                b.UseSetting("ConnectionStrings:Postgres", _infra.ConnectionString);
                b.ConfigureTestServices(s =>
                {
                    // O teste chama o leitor direto; a passada periódica que o host faz ao subir pediria a leitura 0 antes dele.
                    SemLeitorPeriodicoDeFlags.Remover(s);
                    s.RemoveAll<IGitLab>();
                    s.AddSingleton(_gitlab);
                });
            });
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private async Task<ExcecoesHttp.Cenario> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, ExcecoesHttp.Agora).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", ExcecoesHttp.Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            var flag = FlagDoAmbienteEntity.Criar(c.Pipeline.Projeto.Id, "B2", true, "sub", ExcecoesHttp.Agora);
            flag.MarcarAplicado(ExcecoesHttp.Agora).IsSuccess.Should().BeTrue();
            ctx.Add(flag);
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        // Pede a leitura do Projeto (o leitor), espera o consumer criar a pipeline e devolve (Ação, pipeline).
        private async Task<(AcaoBotEntity Acao, long Pipeline)> PedirELerAsync(ExcecoesHttp.Cenario c)
        {
            using (var escopo = _api.Services.CreateScope())
                await escopo.ServiceProvider.GetRequiredService<LeitorDeDivergenciaDeFlag>().PedirLeiturasAsync(Ct);

            for (var i = 0; i < 150; i++)
            {
                await using var ctx = ContextoDoCadastro.Novo(_infra);
                var acao = await ctx.Set<AcaoBotEntity>().AsNoTracking()
                    .Where(a => a.ProjetoId == c.Pipeline.Projeto.Id && a.Tipo == TipoAcaoBot.LerFlags && a.Estado == EstadoAcaoBot.Executando && a.PipelineId != null)
                    .OrderByDescending(a => a.Id).FirstOrDefaultAsync(Ct);
                if (acao is not null)
                    return (acao, acao.PipelineId!.Value);
                await Task.Delay(200, Ct);
            }

            throw new TimeoutException("O consumer não criou a pipeline da leitura ler-flags.");
        }

        private async Task ConcluirAsync()
        {
            using var escopo = _api.Services.CreateScope();
            await escopo.ServiceProvider.GetRequiredService<LeitorDeDivergenciaDeFlag>().ConcluirLeiturasAsync(Ct);
        }

        private async Task<(List<DivergenciaDeFlagEntity> Divergencias, AcaoBotEntity Acao, FlagDoAmbienteEntity Flag)> LerAsync(ExcecoesHttp.Cenario c, long acaoId)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return (
                await ctx.Set<DivergenciaDeFlagEntity>().AsNoTracking().Where(d => d.ProjetoId == c.Pipeline.Projeto.Id).OrderBy(d => d.Id).ToListAsync(Ct),
                await ctx.Set<AcaoBotEntity>().AsNoTracking().SingleAsync(a => a.Id == acaoId, Ct),
                await ctx.Set<FlagDoAmbienteEntity>().AsNoTracking().SingleAsync(f => f.ProjetoId == c.Pipeline.Projeto.Id, Ct));
        }

        [Fact, DisplayName("18 e 19: leitura abre a divergência, a seguinte a resolve e a sem artefato fica incompleta sem mexer em divergência nem no banco de flags")]
        public async Task AbreResolveEFicaIncompleta()
        {
            var c = await CenaAsync();

            var (primeira, pipeline1) = await PedirELerAsync(c);
            primeira.ChaveIdempotencia.Should().EndWith(":ler-flags:producao:0");
            _artefatos[pipeline1] = """{"Features__B2":"false"}""";
            await ConcluirAsync();

            var depoisDaPrimeira = await LerAsync(c, primeira.Id);
            var aberta = depoisDaPrimeira.Divergencias.Should().ContainSingle().Subject;
            (aberta.CodigoFatia, aberta.Esperado, aberta.Real, aberta.ResolvidaEm).Should().Be(("B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado, (DateTime?)null));
            depoisDaPrimeira.Acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            (depoisDaPrimeira.Flag.Ligado, depoisDaPrimeira.Flag.Estado).Should().Be((true, EstadoDoFlag.Aplicado));

            var (segunda, pipeline2) = await PedirELerAsync(c);
            segunda.ChaveIdempotencia.Should().EndWith(":ler-flags:producao:1");
            _artefatos[pipeline2] = """{"Features__B2":"true"}""";
            await ConcluirAsync();

            var depoisDaSegunda = await LerAsync(c, segunda.Id);
            depoisDaSegunda.Divergencias.Should().ContainSingle().Which.ResolvidaEm.Should().NotBeNull();

            var (terceira, _) = await PedirELerAsync(c);
            await ConcluirAsync(); // sem artefato desta pipeline

            var depoisDaTerceira = await LerAsync(c, terceira.Id);
            (depoisDaTerceira.Acao.Estado, depoisDaTerceira.Acao.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
            depoisDaTerceira.Divergencias.Should().ContainSingle().Which.ResolvidaEm.Should().NotBeNull("leitura incompleta não abre nem reabre divergência");
            (depoisDaTerceira.Flag.Ligado, depoisDaTerceira.Flag.Estado).Should().Be((true, EstadoDoFlag.Aplicado));
        }
    }
}
