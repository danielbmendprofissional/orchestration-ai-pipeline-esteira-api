using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Data.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Excecoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Esteira.Domain.Analises;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b.4, "Concorrência" (c): dois lotes simultâneos nunca duplicam tipo vigente do mesmo Ambiente. PostgreSQL real, barreira de verdade.
    [Trait("Fatia", "E2b")]
    public class ExcecoesEmLotePersistenciaTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // Os dois lotes só seguem (Begin, trava, releitura) depois que ambos já localizaram a Etapa: a sobreposição é garantida.
        private sealed class LoteComBarreira(ILoteDeExcecoesRepositorio inner, Barrier barreira) : ILoteDeExcecoesRepositorio
        {
            public async Task<EtapaDoLote?> LocalizarEtapaAsync(Guid entrega, Guid fluxo, EtapaDoFluxo etapa, CancellationToken ct = default)
            {
                var achada = await inner.LocalizarEtapaAsync(entrega, fluxo, etapa, ct);
                await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(30)), ct);
                return achada;
            }

            public Task TravarAsync(long aplicacaoId, AmbienteDeploy ambiente, CancellationToken ct = default) => inner.TravarAsync(aplicacaoId, ambiente, ct);
        }

        private async Task<Result> UmLoteAsync(ExcecoesHttp.Cenario c, Barrier barreira)
        {
            await using var escrita = ContextoDoCadastro.Novo(infra);
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(c.Id, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Publicador]));
            var handler = new AceitarExcecaoEmLoteHandler(
                autorizacao, new LoteComBarreira(new LoteDeExcecoesRepositorio(escrita), barreira), new ReavaliacaoRepositorio(escrita),
                new AplicacaoRepositorio(escrita), new ExcecoesVigentesQuery(leitura, TimeProvider.System), new ExcecaoRepositorio(escrita),
                new UnitOfWork(escrita), new AuditoriaEf(escrita, new UsuarioFalso(c.Publicador), TimeProvider.System), new UsuarioFalso(c.Publicador),
                TimeProvider.System, Substitute.For<IReavaliadorDeEtapas>());
            var r = await handler.Handle(new AceitarExcecaoEmLoteCommand(
                c.Pipeline.Entrega.PublicId, c.Pipeline.Fluxo.PublicId, "qa", "Diretoria", new string('m', 20),
                DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30)), Ct);
            return new Result(r.IsSuccess, r.IsSuccess ? r.Value.Criadas : 0, r.IsSuccess ? r.Value.JaCobertas : 0);
        }

        private sealed record Result(bool Ok, int Criadas, int JaCobertas);

        // O gate grava Análise de Artefato e barra antes do deploy: o lote tem de enxergá-la.
        [Fact, DisplayName("9: o lote usa as Análises da última pipeline, a do gate (antes do deploy) ou a do deploy")]
        public async Task AnalisesDoBloqueio()
        {
            var c = await new ExcecoesHttp(infra).CriarAsync();
            var fluxoId = c.Pipeline.Fluxo.Id;
            async Task Gravar(EscopoAnalise escopo, long pipeline)
            {
                await using var escrita = ContextoDoCadastro.Novo(infra);
                escrita.Add(AnaliseEntity.Criar(fluxoId, AmbienteDeploy.Qa, escopo, null, "opengrep", TipoAnalise.Ferramenta, VereditoAnalise.Reprovado,
                    null, pipeline, ExcecoesHttp.Agora, [new NovoAchado(SeveridadeAchado.Media, "titulo", "r1", null, null, null)]).Value);
                await escrita.SaveChangesAsync(Ct);
            }
            async Task<IEnumerable<(EscopoAnalise, long, int)>> Ler()
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                var lidas = await new ReavaliacaoRepositorio(ctx).ListarAnalisesDoBloqueioAsync(fluxoId, AmbienteDeploy.Qa, Ct);
                return lidas.Select(a => (a.Escopo, a.PipelineGitLabId, a.Achados.Count)).ToList();
            }

            await Gravar(EscopoAnalise.Artefato, 5000);
            (await Ler()).Should().Equal((EscopoAnalise.Artefato, 5000L, 1));

            await Gravar(EscopoAnalise.Deploy, 5001);
            (await Ler()).Should().Equal((EscopoAnalise.Deploy, 5001L, 1));

            await Gravar(EscopoAnalise.Artefato, 6000);
            (await Ler()).Should().Equal((EscopoAnalise.Artefato, 6000L, 1));
        }

        [Fact, DisplayName("Corrida real: dois lotes simultâneos na mesma Etapa não duplicam tipo vigente; um cria, o outro vê tudo já coberto")]
        public async Task DoisLotesSimultaneos()
        {
            var h = new ExcecoesHttp(infra);
            var c = await h.CriarAsync();
            await h.BloquearEtapaQaAsync(c, 4242, (SeveridadeAchado.Alta, "r1"), (SeveridadeAchado.Critica, "r2"), (SeveridadeAchado.Critica, "r3"));
            using var barreira = new Barrier(2);

            var resultados = await Task.WhenAll(UmLoteAsync(c, barreira), UmLoteAsync(c, barreira));

            resultados.Should().OnlyContain(r => r.Ok);
            resultados.Sum(r => r.Criadas).Should().Be(3);
            resultados.Select(r => (r.Criadas, r.JaCobertas)).Should().BeEquivalentTo([(3, 0), (0, 3)]);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var gravadas = await ctx.Set<ExcecaoEntity>().AsNoTracking().Where(e => e.AplicacaoId == c.Id).ToListAsync(Ct);
            gravadas.Select(e => e.ChaveDoTipo).Should().OnlyHaveUniqueItems().And.HaveCount(3);
            gravadas.Should().OnlyContain(e => e.Estado == EstadoExcecao.Ativa && e.Origem == OrigemExcecao.Lote);
        }
    }
}
