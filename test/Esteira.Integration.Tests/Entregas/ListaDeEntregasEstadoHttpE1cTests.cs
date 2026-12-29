using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E1c.3, critério 8: lista e leitura da mesma Entrega, com PostgreSQL real e as flags E4, E6 e E7 ligadas.
    [Trait("Fatia", "E1c")]
    public sealed class ListaDeEntregasEstadoHttpE1cTests : IClassFixture<ApiDeTeste>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static DateTime T0 => CenarioDeEntrega.T0;

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;

        public ListaDeEntregasEstadoHttpE1cTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = api.WithWebHostBuilder(b =>
            {
                foreach (var flag in new[] { "E1b", "E1c", "E3", "E4", "E6", "E7" })
                    b.UseSetting($"Features:{flag}", "true");
            });
        }

        [Fact, DisplayName("Critério 8: concluída pela Liberação, em fila e em rollback saem na lista como na leitura")]
        public async Task ListaIgualALeitura()
        {
            var concluida = await CenarioDeEntrega.CriarAsync(_infra, 1, "B2");
            var emFila = await CenarioDeEntrega.CriarAsync(_infra, 1, "B2");
            var emRollback = await CenarioDeEntrega.CriarAsync(_infra, 1, "B2");

            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                void Definir(object entidade, string propriedade, object valor)
                    => ctx.Entry(entidade).Property(propriedade).CurrentValue = valor;

                void Publicar(FluxoEntity fluxo)
                {
                    foreach (var etapa in fluxo.Etapas)
                    {
                        Definir(etapa, nameof(EtapaFluxoEntity.Estado), EstadoEtapa.Concluido);
                    }
                }

                // Carregadas no contexto (rastreadas, com o token de concorrência) para alterar.
                Task<EntregaEntity> CarregarAsync(CenarioDeEntrega c)
                    => ctx.Set<EntregaEntity>().Include(e => e.Fluxos).ThenInclude(f => f.Etapas).FirstAsync(e => e.Id == c.Entrega.Id, Ct);
                var encerrada = await CarregarAsync(concluida);
                var comRollback = await CarregarAsync(emRollback);

                // Concluída pela Liberação.
                Publicar(encerrada.Fluxos[0]);
                Definir(encerrada, nameof(EntregaEntity.LiberacaoDecididaEm), T0.AddHours(1));
                Definir(encerrada, nameof(EntregaEntity.Situacao), SituacaoEntrega.Encerrada);
                var liberacao = LiberacaoDaFatiaEntity.Criar(concluida.Aplicacao.Id, concluida.Entrega.Id, "B2", false, T0);
                liberacao.Decidir("sub-n", "Negocio", T0.AddHours(1)).IsSuccess.Should().BeTrue();
                liberacao.MarcarLiberada(T0.AddHours(2)).IsSuccess.Should().BeTrue();
                ctx.Add(liberacao);

                // Em fila do hml (ocupado por outro Fluxo).
                var naFila = emFila.Entrega.Fluxos[0];
                var ocupacao = OcupacaoAmbienteEntity.Reservar(null, naFila.ProjetoId, AmbienteDeploy.Hml, long.MaxValue, T0).Value;
                ctx.Add(FilaAmbienteEntity.Entrar(ocupacao, [], naFila.ProjetoId, AmbienteDeploy.Hml, naFila.Id, T0).Value!);

                // Revertido, com o rollback do Projeto aberto.
                var revertido = comRollback.Fluxos[0];
                Publicar(revertido);
                Definir(revertido, nameof(FluxoEntity.RevertidoEm), T0.AddHours(1));
                Definir(comRollback, nameof(EntregaEntity.Situacao), SituacaoEntrega.Encerrada);
                ctx.Add(RollbackDoProjetoEntity.Pedir(
                    revertido.ProjetoId, emRollback.Entrega.Id, revertido.Id, revertido.Id, new string('b', 40),
                    "motivo do rollback", "sub-p", "Publicador", T0.AddHours(1)).Value);

                await ctx.SaveChangesAsync(Ct);
            }

            var sessao = await ExcecoesHttp.SessaoAsync(_ligada, $"sub-e1c-{Guid.NewGuid():N}", ["mor"]);
            var cenarios = new[] { concluida, emFila, emRollback };
            var filtro = string.Join("&", cenarios.Select(c => $"aplicacaoId={c.Aplicacao.PublicId}"));
            var lista = (await GetAsync($"/api/v1/entregas?grupo=todas&{filtro}", sessao)).AsArray();
            lista.Should().HaveCount(3);

            var itens = new List<JsonNode>();
            foreach (var cenario in cenarios)
            {
                var leitura = await GetAsync($"/api/v1/entregas/{cenario.Entrega.PublicId}", sessao);
                var item = lista.Single(i => i!["id"]!.GetValue<Guid>() == cenario.Entrega.PublicId)!;
                Resumo(item).Should().Be(Resumo(leitura));
                itens.Add(item);
            }

            itens.Select(i => i["estado"]!.GetValue<string>()).Should().Equal("concluida", "em-andamento", "em-rollback");
            itens.Select(i => i["fluxos"]![0]!["estado"]!.GetValue<string>()).Should().Equal("em-andamento", "em-fila", "em-rollback");
            itens.Select(i => i["liberacao"]!.GetValue<string>()).Should().Equal("liberada", "nao-iniciada", "nao-iniciada");

            // Em rollback ainda pede ação: fica em Abertas, mesmo com a Entrega já encerrada.
            async Task<List<Guid>> DoGrupoAsync(string grupo)
                => (await GetAsync($"/api/v1/entregas?grupo={grupo}&{filtro}", sessao)).AsArray().Select(i => i!["id"]!.GetValue<Guid>()).ToList();
            (await DoGrupoAsync("abertas")).Should().BeEquivalentTo([emFila.Entrega.PublicId, emRollback.Entrega.PublicId]);
            (await DoGrupoAsync("concluidas")).Should().Equal(concluida.Entrega.PublicId);

            // Rollback concluído: sai de Abertas e vai para Concluídas.
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var rollback = await ctx.Set<RollbackDoProjetoEntity>().SingleAsync(r => r.EntregaId == emRollback.Entrega.Id, Ct);
                rollback.Iniciar(T0).IsSuccess.Should().BeTrue();
                rollback.Concluir(T0.AddHours(2)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            (await DoGrupoAsync("abertas")).Should().Equal(emFila.Entrega.PublicId);
            (await DoGrupoAsync("concluidas")).Should().BeEquivalentTo([concluida.Entrega.PublicId, emRollback.Entrega.PublicId]);
        }

        private static (string? Estado, string? VezDe, string Fluxos) Resumo(JsonNode entrega)
            => (entrega["estado"]?.GetValue<string>(), entrega["vezDe"]?.GetValue<string>(),
                string.Join(",", entrega["fluxos"]!.AsArray().Select(f => f!["estado"]!.GetValue<string>())));

        private async Task<JsonNode> GetAsync(string url, string sessao)
        {
            var r = await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, url, sessao, tamanho: url.Contains('?') ? 100 : null);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return await ExcecoesHttp.JsonAsync(r);
        }
    }
}
