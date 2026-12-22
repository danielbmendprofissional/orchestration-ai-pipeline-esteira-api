using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Esteira.Integration.Tests.Entregas
{
    // E3c.1 (spec 16, "Dados"): migration expand do pedido de hotfix, índice único de Entrega viva por pedido e Ação do bot do pedido.
    [Trait("Fatia", "E3c")]
    public class HotfixPersistenciaE3cTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static DateTime T0 => CenarioDeEntrega.T0;

        private async Task<(CenarioDeEntrega, PedidoDeHotfixEntity)> CenarioAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var pedido = PedidoDeHotfixEntity.Criar(c.Aplicacao, c.Projetos[0], 42, "Login quebrado", ExecutorDoHotfix.Agente, c.Pessoa, T0).Value;
            await new PedidoDeHotfixRepositorio(ctx).AdicionarAsync(pedido, Ct);
            await ctx.SaveChangesAsync(Ct);
            return (c, pedido);
        }

        private static EntregaEntity Hotfix(CenarioDeEntrega c, PedidoDeHotfixEntity pedido)
            => EntregaEntity.AbrirHotfix(c.Aplicacao, c.Pessoa, c.Projetos[0], true, pedido, T0).Value;

        private async Task<Guid> GravarAsync(EntregaEntity entrega)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
            await ctx.SaveChangesAsync(Ct);
            return entrega.PublicId;
        }

        private async Task AlterarAsync(Guid id, Action<EntregaEntity> acao)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var entrega = (await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(id, Ct))!;
            acao(entrega);
            await ctx.SaveChangesAsync(Ct);
        }

        private async Task<Guid?> EntregaDoPedidoAsync(long pedidoId)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await new PedidoDeHotfixRepositorio(ctx).ObterEntregaDoPedidoAsync(pedidoId, Ct);
        }

        [Fact, DisplayName("E3c: a migration só cria e adiciona (expand): nada é removido, renomeado nem alterado")]
        public void ExpandOnly()
        {
            var tipo = typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Hotfix_E3c" && typeof(Migration).IsAssignableFrom(t));
            var operacoes = ((Migration)Activator.CreateInstance(tipo)!).UpOperations;

            operacoes.OfType<CreateTableOperation>().Select(o => o.Name).Should().BeEquivalentTo("PedidoDeHotfix");
            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation || o is AddColumnOperation
                || o is AddCheckConstraintOperation || o is AddForeignKeyOperation);
        }

        [Fact, DisplayName("E3c: pedido único por Aplicação e issue")]
        public async Task PedidoUnico()
        {
            var (c, _) = await CenarioAsync();
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await new PedidoDeHotfixRepositorio(ctx).AdicionarAsync(
                PedidoDeHotfixEntity.Criar(c.Aplicacao, c.Projetos[0], 42, "Outro", ExecutorDoHotfix.Humano, c.Pessoa, T0).Value, Ct);

            var gravar = async () => await ctx.SaveChangesAsync(Ct);

            (await gravar.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which.SqlState.Should().Be("23505");
        }

        [Fact, DisplayName("E3c: persiste e relê o pedido e o Fluxo PATCH sem Fatias")]
        public async Task Persiste()
        {
            var (c, pedido) = await CenarioAsync();
            var id = await GravarAsync(Hotfix(c, pedido));

            await using var ctx = ContextoDoCadastro.Novo(infra);
            var lido = (await new PedidoDeHotfixRepositorio(ctx).ObterAsync(c.Aplicacao.Id, 42, Ct))!;
            (lido.Motivo, lido.Executor, lido.ProjetoId, lido.PedidoPorPessoaId).Should().Be(("Login quebrado", ExecutorDoHotfix.Agente, c.Projetos[0].Id, c.Pessoa.Id));
            var entrega = (await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(id, Ct))!;
            (entrega.Tipo, entrega.PedidoDeHotfixId).Should().Be((TipoEntrega.Hotfix, (long?)pedido.Id));
            entrega.Fluxos.Single().TipoMudanca.Should().Be(TipoMudanca.Patch);
            entrega.Fluxos.Single().Fatias.Should().BeEmpty();
            (await EntregaDoPedidoAsync(pedido.Id)).Should().Be(id);
        }

        [Fact, DisplayName("23: duas aberturas simultâneas do mesmo pedido: só uma Entrega viva")]
        public async Task CorridaDeAbertura()
        {
            var (c, pedido) = await CenarioAsync();
            var barreira = new Barrier(2);

            async Task<string?> Abrir()
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                await new EntregaRepositorio(ctx).AdicionarAsync(Hotfix(c, pedido), Ct);
                barreira.SignalAndWait(TimeSpan.FromSeconds(30), Ct);
                try
                {
                    await ctx.SaveChangesAsync(Ct);
                    return null;
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
                {
                    return pg.ConstraintName;
                }
            }

            var resultados = await Task.WhenAll(Task.Run(Abrir, Ct), Task.Run(Abrir, Ct));

            resultados.Should().ContainSingle(r => r == null);
            resultados.Should().ContainSingle(r => r == "IX_Entrega_PedidoDeHotfixId");
        }

        [Fact, DisplayName("23: cancelada a Entrega, o pedido volta a disponível e aceita nova abertura")]
        public async Task CanceladaLibera()
        {
            var (c, pedido) = await CenarioAsync();
            var id = await GravarAsync(Hotfix(c, pedido));

            await AlterarAsync(id, e =>
            {
                e.Fluxos[0].Cancelar(DestinoDoCodigo.Absorver, "motivo do cancelamento", "sub", "Fulana", T0).IsSuccess.Should().BeTrue();
                e.EncerrarSeCancelada().Should().BeTrue();
            });

            (await EntregaDoPedidoAsync(pedido.Id)).Should().BeNull();
            var nova = await GravarAsync(Hotfix(c, pedido));
            (await EntregaDoPedidoAsync(pedido.Id)).Should().Be(nova);
        }

        [Fact, DisplayName("23: superada a Entrega, o pedido volta a disponível e aceita nova abertura")]
        public async Task SuperadaLibera()
        {
            var (c, pedido) = await CenarioAsync();
            var id = await GravarAsync(Hotfix(c, pedido));

            await AlterarAsync(id, e =>
            {
                e.Fluxos[0].Superar(e.Fluxos[0].Id + 1000, T0).IsSuccess.Should().BeTrue();
                e.EncerrarSeSuperada().Should().BeTrue();
            });

            (await EntregaDoPedidoAsync(pedido.Id)).Should().BeNull();
            var nova = await GravarAsync(Hotfix(c, pedido));
            (await EntregaDoPedidoAsync(pedido.Id)).Should().Be(nova);
        }

        [Fact, DisplayName("E3c: a Ação do bot do pedido grava sem Fatia e a chave é única")]
        public async Task AcaoDoPedido()
        {
            var (c, pedido) = await CenarioAsync();
            AcaoBotEntity Nova() => AcaoBotEntity.CriarDeHotfix(c.Aplicacao.Id, pedido.Id, c.Projetos[0].Id, 9, TipoAcaoBot.Aprovar, 0, c.Pessoa.Id, null, T0).Value;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(Nova());
                await ctx.SaveChangesAsync(Ct);
                var lida = await ctx.Set<AcaoBotEntity>().AsNoTracking().SingleAsync(a => a.PedidoDeHotfixId == pedido.Id, Ct);
                lida.FatiaCodigo.Should().BeNull();
            }

            await using var outra = ContextoDoCadastro.Novo(infra);
            outra.Add(Nova());
            var gravar = async () => await outra.SaveChangesAsync(Ct);

            (await gravar.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which.SqlState.Should().Be("23505");
        }
    }
}
