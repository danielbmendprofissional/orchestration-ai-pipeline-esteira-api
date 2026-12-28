using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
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
    // E7.5 (critérios 18 e 19), PostgreSQL real: o leitor lê o features.env do repositório de deploy (GitLab falso), abre a divergência, resolve
    // quando volta a bater e, sem conseguir ler, não mexe em nada. Não cria Ação nem pipeline.
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // o leitor varre todos os Projetos com flag do banco; não roda em paralelo com LiberacaoCorridasE7Tests
    public sealed class LeitorDeDivergenciaDeFlagE7Tests : IClassFixture<ApiDeTeste>, IClassFixture<BancoProprio>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _api;
        private Result<string?> _arquivo = Result<string?>.Sucesso(null);

        public LeitorDeDivergenciaDeFlagE7Tests(ApiDeTeste api, BancoProprio banco)
        {
            _infra = banco.Infra;
            _gitlab.ObterArquivoDoRepositorioAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(_ => _arquivo);
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:E1b", "true");
                b.UseSetting("Features:E3", "true");
                b.UseSetting("Features:E4", "true");
                b.UseSetting("Features:E7", "true");
                b.UseSetting("ConnectionStrings:Postgres", _infra.ConnectionString);
                b.ConfigureTestServices(s =>
                {
                    // O teste chama o leitor direto, sem a passada periódica do host.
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
            ctx.Add(DestinoEntity.Criar(c.Pipeline.Projeto.Id, AmbienteDeploy.Producao, "local", new Dictionary<string, string>(), 1).Value);
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task LerAsync()
        {
            using var escopo = _api.Services.CreateScope();
            await escopo.ServiceProvider.GetRequiredService<LeitorDeDivergenciaDeFlag>().ExecutarAsync(Ct);
        }

        private async Task<List<DivergenciaDeFlagEntity>> DivergenciasAsync(ExcecoesHttp.Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<DivergenciaDeFlagEntity>().AsNoTracking().Where(d => d.ProjetoId == c.Pipeline.Projeto.Id).OrderBy(d => d.Id).ToListAsync(Ct);
        }

        [Fact, DisplayName("18 e 19: a leitura abre a divergência, a seguinte a resolve e a que falha não mexe em nada; nenhuma Ação é criada")]
        public async Task AbreResolveEFicaIncompleta()
        {
            var c = await CenaAsync();

            _arquivo = Result<string?>.Sucesso("Features__B2=false\n");
            await LerAsync();
            var aberta = (await DivergenciasAsync(c)).Should().ContainSingle().Subject;
            (aberta.CodigoFatia, aberta.Esperado, aberta.Real, aberta.ResolvidaEm).Should().Be(("B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado, (DateTime?)null));

            _arquivo = Result<string?>.Sucesso("Features__B2=true\n");
            await LerAsync();
            (await DivergenciasAsync(c)).Should().ContainSingle().Which.ResolvidaEm.Should().NotBeNull();

            _arquivo = Result<string?>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Unavailable));
            await LerAsync();
            (await DivergenciasAsync(c)).Should().ContainSingle().Which.ResolvidaEm.Should().NotBeNull("leitura incompleta não abre nem reabre divergência");

            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<AcaoBotEntity>().AsNoTracking().CountAsync(a => a.ProjetoId == c.Pipeline.Projeto.Id && a.Tipo == TipoAcaoBot.LerFlags, Ct)).Should().Be(0);
        }
    }
}
