using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Esteira.Integration.Tests.Entregas
{
    // E3.1 (spec 05-aprovacoes-e-atalho.md, "Dados"): colunas novas e nulas em EtapaFluxo; Etapa reprovada lida de volta.
    [Trait("Fatia", "E3")]
    public class EtapaFluxoAprovacaoPersistenciaTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("A migration só acrescenta colunas em EtapaFluxo, nulas ou com padrão (expand-only)")]
        public void ExpandOnly()
        {
            var migracao = (Migration)Activator.CreateInstance(
                typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Aprovacoes_E3" && typeof(Migration).IsAssignableFrom(t)))!;

            var colunas = migracao.UpOperations.Should().OnlyContain(o => o is AddColumnOperation).And.Subject.Cast<AddColumnOperation>().ToList();
            colunas.Select(c => c.Name).Should().BeEquivalentTo(["DecididaPorSub", "DecididaPorNome", "DecididaEm", "MotivoDaDecisao", "Autoaprovacao", "ConfirmadaEm"]);
            colunas.Should().OnlyContain(c => c.Table == "EtapaFluxo" && c.Schema == "esteira");
            colunas.Where(c => c.Name != "Autoaprovacao").Should().OnlyContain(c => c.IsNullable);
            colunas.Single(c => c.Name == "Autoaprovacao").DefaultValue.Should().Be(false);
        }

        [Fact, DisplayName("Critério 3: Etapa reprovada com quem, quando e motivo é lida de volta, com texto reprovada no banco")]
        public async Task LeReprovadaDeVolta()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var t = CenarioDeEntrega.T0.AddMinutes(1);
            var decisor = Esteira.Domain.Aplicacoes.PessoaEntity.Criar("sub-dec", "Decisor", "d@x.com", t);

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var qa = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo().PublicId, Ct))!.Etapa(EtapaDoFluxo.Qa);
                qa.IniciarExecucao(1, t);
                qa.AplicarStatusDaPipeline("success", t.AddMinutes(1));
                qa.Reprovar(decisor, "reprovada por falta de testes", t.AddMinutes(2)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var lida = (await new EntregaRepositorio(leitura).ObterFluxoPorPublicIdAsync(c.Fluxo().PublicId, Ct))!.Etapa(EtapaDoFluxo.Qa);
            (lida.Estado, lida.DecididaPorSub, lida.DecididaPorNome, lida.DecididaEm, lida.MotivoDaDecisao, lida.Autoaprovacao, lida.ConfirmadaEm)
                .Should().Be((EstadoEtapa.Reprovada, "sub-dec", "Decisor", (DateTime?)t.AddMinutes(2), "reprovada por falta de testes", false, (DateTime?)null));
        }
    }
}
