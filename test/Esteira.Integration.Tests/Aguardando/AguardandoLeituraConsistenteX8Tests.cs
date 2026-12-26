using System.ComponentModel;
using System.Data.Common;
using AwesomeAssertions;
using Esteira.Application.Aguardando;
using Esteira.Application.Common.Events;
using Esteira.Application.Fatias;
using Esteira.Data.Aguardando;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Events;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Aguardando
{
    // X8: uma decisão gravada no meio da leitura da caixa não pode derrubar a fonte (GET /api/v1/aguardando respondia 500).
    // PostgreSQL real; o interceptor grava a aprovação logo depois da primeira consulta das Entregas.
    [Trait("Fatia", "X8")]
    public sealed class AguardandoLeituraConsistenteX8Tests(InfraestruturaFixture infra)
    {
        private sealed class GravaNoMeioDaLeitura(int depoisDaConsulta, Func<Task> gravar) : DbCommandInterceptor
        {
            private int _consultas;

            public int Consultas => _consultas;

            public override async ValueTask<DbDataReader> ReaderExecutedAsync(
                DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
            {
                // As consultas das Entregas (a raiz e uma por coleção, se divididas) são as que filtram pela Situação.
                if (command.CommandText.Contains("\"Situacao\"", StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref _consultas) == depoisDaConsulta)
                    await gravar();
                return result;
            }
        }

        [Theory, DisplayName("X8: a Etapa aprovada durante a leitura da caixa não quebra a fonte das Etapas")]
        [InlineData(1)]
        [InlineData(2)]
        public async Task AprovacaoNoMeioDaLeitura(int depoisDaConsulta)
        {
            var c = await new ExcecoesHttp(infra).CriarAsync();
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
                qa.IniciarExecucao(5000, Agora.AddMinutes(-5)).IsSuccess.Should().BeTrue();
                qa.AplicarStatusDaPipeline("success", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            var interceptor = new GravaNoMeioDaLeitura(depoisDaConsulta, async () =>
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                var quem = PessoaEntity.Criar($"sub-quem-{Guid.NewGuid():N}", "Aprova", "a@x.com", Agora);
                ctx.Add(quem);
                await ctx.SaveChangesAsync(Ct);
                fluxo.Etapa(EtapaDoFluxo.Qa).Aprovar(quem, c.Pipeline.Pessoa.Id, false, null, Agora.AddMinutes(-1)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            });
            await using var leitura = Leitura(interceptor);

            var itens = await new FonteDeEtapasAguardando(leitura).ListarAsync(Caixa(c, c.Aprovador), Ct);

            // Com a leitura numa consulta só, o caso "depois da 2ª" nem chega a gravar.
            interceptor.Consultas.Should().BePositive();
            // A leitura é um retrato de antes da aprovação: o item do qa ainda está lá, inteiro.
            itens.Should().ContainSingle().Which.Id.Should().Be($"aprovar-etapa:{c.Pipeline.Entrega.PublicId}:qa");
        }

        [Theory, DisplayName("X8: o gate liberado durante a leitura da caixa não quebra a fonte do que corrigir")]
        [InlineData(1)]
        [InlineData(2)]
        public async Task DesbloqueioNoMeioDaLeitura(int depoisDaConsulta)
        {
            var c = await new ExcecoesHttp(infra).CriarAsync();
            await NoQaAsync(c, qa =>
            {
                qa.IniciarExecucao(5000, Agora.AddMinutes(-5)).IsSuccess.Should().BeTrue();
                qa.Bloquear("resultado.bloqueado", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
            });
            var interceptor = new GravaNoMeioDaLeitura(depoisDaConsulta,
                () => NoQaAsync(c, qa => qa.Desbloquear(Agora.AddMinutes(-1)).IsSuccess.Should().BeTrue()));
            await using var leitura = Leitura(interceptor);

            var itens = await new FonteParaCorrigir(leitura).ListarAsync(Caixa(c, c.Pipeline.Pessoa.Sub), Ct);

            interceptor.Consultas.Should().BePositive();
            itens.Should().ContainSingle().Which.Id.Should().Be($"corrigir-gate:{c.Pipeline.Entrega.PublicId}:qa");
        }

        [Theory, DisplayName("X8: a Entrega encerrada durante a leitura da orquestração não devolve Fluxo sem Etapas")]
        [InlineData(1)]
        [InlineData(2)]
        public async Task EncerramentoNoMeioDaLeituraDaOrquestracao(int depoisDaConsulta)
        {
            var c = await new ExcecoesHttp(infra).CriarAsync();
            var interceptor = new GravaNoMeioDaLeitura(depoisDaConsulta, async () =>
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                await ctx.Set<EntregaEntity>().Where(e => e.Id == c.Pipeline.Entrega.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.Situacao, SituacaoEntrega.Encerrada), Ct);
            });
            await using var ctxLeitura = new EsteiraContext(
                new DbContextOptionsBuilder<EsteiraContext>().UsarPostgres(infra.ConnectionString).AddInterceptors(interceptor).Options,
                Substitute.For<IDomainEventDispatcher>());

            var entregas = await new ConsultasDaOrquestracao(ctxLeitura)
                .ListarEntregasAbertasComFluxosAnterioresAsync(c.Pipeline.Projeto.Id, long.MaxValue, Ct);

            interceptor.Consultas.Should().BePositive();
            var fluxo = entregas.Should().ContainSingle().Which.Fluxos.Should().ContainSingle().Subject;
            fluxo.Etapas.Should().HaveCount(4);
        }

        private EsteiraReadContext Leitura(IInterceptor interceptor)
            => new(new DbContextOptionsBuilder<EsteiraReadContext>().UsarPostgres(infra.ConnectionString).AddInterceptors(interceptor).Options);

        private static ContextoDaCaixa Caixa(Cenario c, string sub)
            => new([new AplicacaoNoPainel(c.AplicacaoId, "App", "APP", "grupo", null, null, [])], sub, false);

        private async Task NoQaAsync(Cenario c, Action<EtapaFluxoEntity> mudar)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            mudar(fluxo.Etapa(EtapaDoFluxo.Qa));
            await ctx.SaveChangesAsync(Ct);
        }
    }
}
