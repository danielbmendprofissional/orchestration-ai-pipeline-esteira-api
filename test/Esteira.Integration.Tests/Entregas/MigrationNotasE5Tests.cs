using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.IoC;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Esteira.Integration.Tests.Entregas
{
    // E5.1 (spec 08-notas-de-entrega.md, "Dados"): migration expand-only, índices únicos, jsonb, Versao como token, flag Features:E5.
    [Trait("Fatia", "E5")]
    public class MigrationNotasE5Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static Migration Migracao()
            => (Migration)Activator.CreateInstance(
                typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Notas_E5" && typeof(Migration).IsAssignableFrom(t)))!;

        private async Task<List<string>> Consulta(string sql)
        {
            await using var conexao = new NpgsqlConnection(infra.ConnectionString);
            await conexao.OpenAsync(Ct);
            await using var cmd = new NpgsqlCommand(sql, conexao);
            var l = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync(Ct);
            while (await r.ReadAsync(Ct)) l.Add(r.GetString(0));
            return l;
        }

        [Fact, DisplayName("Expand-only: só cria tabelas/índices e adiciona coluna anulável; nada de drop, rename nem not-null sem default")]
        public void ExpandOnly()
        {
            var operacoes = Migracao().UpOperations;

            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation || o is AddColumnOperation);
            operacoes.OfType<AddColumnOperation>().Select(c => $"{c.Table}.{c.Name}").Should().BeEquivalentTo("Fluxo.NotasGeradasEm");
            operacoes.OfType<AddColumnOperation>().Should().OnlyContain(c => c.IsNullable);
            operacoes.OfType<CreateTableOperation>().Select(t => t.Name).Should().BeEquivalentTo("NotaDeEntrega", "InsumoDasNotas");
        }

        [Fact, DisplayName("Tabelas, índices únicos (FluxoId+CodigoFatia; FluxoId), colunas jsonb e NotasGeradasEm existem")]
        public async Task EstruturaNoBanco()
        {
            (await Consulta("select table_name from information_schema.tables where table_schema='esteira' and table_name in ('NotaDeEntrega','InsumoDasNotas')"))
                .Should().BeEquivalentTo("NotaDeEntrega", "InsumoDasNotas");

            (await Consulta("select indexdef from pg_indexes where schemaname='esteira' and tablename='NotaDeEntrega' and indexdef like 'CREATE UNIQUE%'"))
                .Should().Contain(d => d.Contains("(\"FluxoId\", \"CodigoFatia\")"));
            (await Consulta("select indexdef from pg_indexes where schemaname='esteira' and tablename='InsumoDasNotas' and indexdef like 'CREATE UNIQUE%'"))
                .Should().Contain(d => d.Contains("(\"FluxoId\")"));

            (await Consulta("select column_name || ':' || data_type from information_schema.columns where table_schema='esteira' and table_name='InsumoDasNotas' and column_name in ('Endpoints','Rotas','Screenshots')"))
                .Should().BeEquivalentTo("Endpoints:jsonb", "Rotas:jsonb", "Screenshots:jsonb");
            (await Consulta("select is_nullable from information_schema.columns where table_schema='esteira' and table_name='Fluxo' and column_name='NotasGeradasEm'"))
                .Should().Equal("YES");
        }

        [Fact, DisplayName("Critério 10: o banco recusa a segunda Nota do mesmo Fluxo e Fatia, e o segundo insumo do mesmo Fluxo")]
        public async Task IndicesUnicosRecusam()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var fluxoId = c.Fluxo().Id;

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(NotaDeEntregaEntity.Criar(fluxoId, "B2", "t", "x", CenarioDeEntrega.T0).Value);
                ctx.Add(InsumoDasNotasEntity.Criar(fluxoId, [new EndpointMudado("GET", "/x", "adicionado", null)], [], [], CenarioDeEntrega.T0).Value);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var ctx2 = ContextoDoCadastro.Novo(infra);
            ctx2.Add(NotaDeEntregaEntity.Criar(fluxoId, "B2", "t2", "y", CenarioDeEntrega.T0).Value);
            var nota = async () => await ctx2.SaveChangesAsync(Ct);
            (await nota.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which.SqlState.Should().Be("23505");

            await using var ctx3 = ContextoDoCadastro.Novo(infra);
            ctx3.Add(InsumoDasNotasEntity.Criar(fluxoId, [], [], [], CenarioDeEntrega.T0).Value);
            var insumo = async () => await ctx3.SaveChangesAsync(Ct);
            (await insumo.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which.SqlState.Should().Be("23505");
        }

        [Fact, DisplayName("Insumos fazem round-trip pelo jsonb e Nota lê com Origem em texto kebab-case")]
        public async Task RoundTrip()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var fluxoId = c.Fluxo().Id;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(InsumoDasNotasEntity.Criar(fluxoId, [new EndpointMudado("GET", "/x", "alterado", "r")], [new RotaMudada("/a", "removido")],
                    [new ScreenshotDaRota("/a", "https://ci.exemplo.com/s.png")], CenarioDeEntrega.T0).Value);
                var nota = NotaDeEntregaEntity.Criar(fluxoId, "B2", "t", "x", CenarioDeEntrega.T0).Value;
                nota.Editar("novo", "sub", "Fulano", CenarioDeEntrega.T0);
                ctx.Add(nota);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var insumo = await leitura.Set<InsumoDasNotasEntity>().SingleAsync(i => i.FluxoId == fluxoId, Ct);
            insumo.Endpoints.Should().Equal(new EndpointMudado("GET", "/x", "alterado", "r"));
            insumo.Rotas.Should().Equal(new RotaMudada("/a", "removido"));
            insumo.Screenshots.Should().Equal(new ScreenshotDaRota("/a", "https://ci.exemplo.com/s.png"));

            var lida = await leitura.Set<NotaDeEntregaEntity>().SingleAsync(n => n.FluxoId == fluxoId, Ct);
            (lida.Origem, lida.Versao, lida.EditadaPorNome).Should().Be((OrigemDaNota.Editada, 2, "Fulano"));
            (await leitura.Database.SqlQuery<string>($"SELECT \"Origem\" AS \"Value\" FROM esteira.\"NotaDeEntrega\" WHERE \"FluxoId\" = {fluxoId}").SingleAsync(Ct))
                .Should().Be("editada");
        }

        [Fact, DisplayName("Critério 10: duas edições com a mesma Versao -> a segunda dá DbUpdateConcurrencyException (token Versao)")]
        public async Task VersaoEhToken()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(NotaDeEntregaEntity.Criar(c.Fluxo().Id, "B2", "t", "x", CenarioDeEntrega.T0).Value);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var a = ContextoDoCadastro.Novo(infra);
            await using var b = ContextoDoCadastro.Novo(infra);
            var na = await a.Set<NotaDeEntregaEntity>().SingleAsync(n => n.FluxoId == c.Fluxo().Id, Ct);
            var nb = await b.Set<NotaDeEntregaEntity>().SingleAsync(n => n.FluxoId == c.Fluxo().Id, Ct);
            na.Editar("A", "s", "N", CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
            nb.Regenerar("t", "B").IsSuccess.Should().BeTrue();

            await a.SaveChangesAsync(Ct);
            var segunda = async () => await b.SaveChangesAsync(Ct);
            await segunda.Should().ThrowAsync<DbUpdateConcurrencyException>();
        }

        [Fact, DisplayName("Features:E5 sem Features:E4 ligada continua desligada")]
        public void FlagExigeE4()
            => new OpcoesDaOrquestracao(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Features:E5"] = "true" }).Build()).E5Ligada.Should().BeFalse();

        [Theory, DisplayName("Features:E5 só liga com true; ausente = desligado")]
        [InlineData("true", true)]
        [InlineData("false", false)]
        [InlineData("talvez", false)]
        [InlineData(null, false)]
        public void Flag(string? valor, bool esperado)
        {
            var dados = new Dictionary<string, string?> { ["Features:E4"] = "true" };
            if (valor is not null) dados["Features:E5"] = valor;
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(dados).Build();

            new OpcoesDaOrquestracao(cfg).E5Ligada.Should().Be(esperado);
        }
    }
}
