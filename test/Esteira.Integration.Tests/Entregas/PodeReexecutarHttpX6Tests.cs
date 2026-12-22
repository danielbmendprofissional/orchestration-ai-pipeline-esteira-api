using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // X6 (critério 8): a leitura (PostgreSQL real) enxerga a mesma trava que faz a rota Reexecutar recusar.
    [Trait("Fatia", "X6")]
    public sealed class PodeReexecutarHttpX6Tests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;

        public PodeReexecutarHttpX6Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:E1b", "true");
                b.UseSetting("Features:E3", "true");
                b.UseSetting("Features:E4", "true");
            });
        }

        [Fact, DisplayName("8: reexecução ainda pedida: a rota responde 409 e a leitura devolve podeReexecutar falso")]
        public async Task TravaDeSegundoClique()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(PessoaEntity.Criar(c.Aprovador, "Pessoa de teste", $"{c.Aprovador}@x.com", Agora));
                await ctx.SaveChangesAsync(Ct);
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
                qa.IniciarExecucao(4711, Agora.AddMinutes(-20)).IsSuccess.Should().BeTrue();
                qa.AplicarStatusDaPipeline("failed", Agora.AddMinutes(-10)).IsSuccess.Should().BeTrue();
                qa.Reexecutar(Agora.AddMinutes(-9)).IsSuccess.Should().BeTrue();
                // Gravada direto, sem mensagem no outbox: nenhum consumer a tira de `pedida`.
                var pessoa = ctx.Set<PessoaEntity>().Local.Single(p => p.Sub == c.Aprovador);
                var aplicacaoId = c.Pipeline.Entrega.AplicacaoId;
                ctx.Add(AcaoBotEntity.CriarDeFluxo(aplicacaoId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.Reexecutar, AmbienteDeploy.Qa,
                    qa.TentativasDeDisparo, pessoa.Id, Agora.AddMinutes(-9)).Value);
                await ctx.SaveChangesAsync(Ct);
            }

            var sessao = await SessaoAsync(_api, c.Aprovador);
            var rota = await EnviarAsync(_api, HttpMethod.Post,
                $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/etapas/qa/reexecutar", sessao, new { });
            var leitura = await JsonAsync(await EnviarAsync(_api, HttpMethod.Get, $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}", sessao));

            rota.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var fluxoLido = leitura["fluxos"]![0]!;
            fluxoLido["permissoes"]!["podeReexecutar"]!.GetValue<bool>().Should().BeFalse();
            fluxoLido["etapas"]!.AsArray().Single(e => e!["etapa"]!.GetValue<string>() == "qa")!["podeReexecutar"]!.GetValue<bool>().Should().BeFalse();
        }
    }
}
