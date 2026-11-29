using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Common.Events;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Events;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Esteira.Integration.Tests.Aplicacoes
{
    // A1b.1 (critério 7): AlterColumn text -> varchar(N) nas cinco colunas, sem truncar, contra PostgreSQL real.
    [Trait("Fatia", "A1b")]
    public class MigrationLimitesA1bTests(InfraestruturaFixture infra)
    {
        private const string MigracaoAnterior = "20261128124059_Analises_E2";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly (string Tabela, string Coluna, int Limite)[] Colunas =
        [
            ("Aplicacao", "Nome", 120), ("Aplicacao", "Sigla", 20), ("Aplicacao", "GrupoGitLabCaminho", 255),
            ("PapelAplicacao", "Usuario", 100), ("Destino", "Nome", 100),
        ];

        private async Task<NpgsqlConnection> BancoNovoAsync(string nome)
        {
            await using (var admin = new NpgsqlConnection(infra.ConnectionString))
            {
                await admin.OpenAsync(Ct);
                await using var cmd = new NpgsqlCommand($"create database \"{nome}\"", admin);
                await cmd.ExecuteNonQueryAsync(Ct);
            }
            var cs = new NpgsqlConnectionStringBuilder(infra.ConnectionString) { Database = nome, Pooling = false, PersistSecurityInfo = true }.ConnectionString;
            var conexao = new NpgsqlConnection(cs);
            await conexao.OpenAsync(Ct);
            return conexao;
        }

        private static async Task<object?> Escalar(NpgsqlConnection c, string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            return await cmd.ExecuteScalarAsync(Ct);
        }

        private static async Task Exec(NpgsqlConnection c, string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        private static IMigrator Migrador(NpgsqlConnection c, out EsteiraContext ctx)
        {
            var opcoes = new DbContextOptionsBuilder<EsteiraContext>().UsarPostgres(c.ConnectionString).Options;
            ctx = new EsteiraContext(opcoes, new SemDespacho());
            return ctx.GetService<IMigrator>();
        }

        private sealed class SemDespacho : IDomainEventDispatcher
        {
            public Task DispatchAsync(IEnumerable<IDomainEvent> eventos, CancellationToken cancellationToken = default)
                => Task.CompletedTask;
        }

        private static string Uuid(int n) => $"00000000-0000-0000-0000-{n:D12}";

        private static Task SemearAsync(NpgsqlConnection c, string nomeApp, string sigla, string grupo, string usuario, string nomeDestino) => Exec(c, $@"
insert into esteira.""Aplicacao"" (""Nome"",""Sigla"",""GrupoGitLabId"",""GrupoGitLabCaminho"",""Ativa"",""PublicId"") values ('{nomeApp}','{sigla}',1,'{grupo}',true,'{Uuid(1)}');
insert into esteira.""Projeto"" (""AplicacaoId"",""ProjetoGitLabId"",""Caminho"",""Nome"",""Stack"",""Ativo"",""PublicId"") values (1,10,'g/p','Proj','dotnet',true,'{Uuid(3)}');
insert into esteira.""Destino"" (""ProjetoId"",""Ambiente"",""Nome"",""Configuracao"",""Ordem"",""PublicId"") values (1,'qa','{nomeDestino}','{{}}',0,'{Uuid(5)}');
insert into esteira.""PapelAplicacao"" (""AplicacaoId"",""Usuario"",""Papel"",""PublicId"") values (1,'{usuario}','membro','{Uuid(7)}');");

        [Fact, DisplayName("Deve manter as linhas com os mesmos valores (inclusive no limite exato) e trocar só o tipo das cinco colunas")]
        public async Task Migration_MantemValores()
        {
            await using var c = await BancoNovoAsync("a1b_mantem");
            var migrador = Migrador(c, out var ctx);
            await using var _ = ctx;
            await migrador.MigrateAsync(MigracaoAnterior, Ct);
            await SemearAsync(c, new string('n', 120), new string('s', 20), new string('g', 255), new string('u', 100), new string('d', 100));

            await migrador.MigrateAsync(null, Ct);

            (await Escalar(c, "select length(\"Nome\")||'/'||length(\"Sigla\")||'/'||length(\"GrupoGitLabCaminho\") from esteira.\"Aplicacao\"")).Should().Be("120/20/255");
            (await Escalar(c, "select length(\"Usuario\") from esteira.\"PapelAplicacao\"")).Should().Be(100);
            (await Escalar(c, "select length(\"Nome\") from esteira.\"Destino\"")).Should().Be(100);
            (await Escalar(c, "select count(*) from esteira.\"Aplicacao\"")).Should().Be(1L);
            (await Escalar(c, "select character_maximum_length from information_schema.columns where table_schema='esteira' and table_name='Aplicacao' and column_name='Nome'")).Should().Be(120);
        }

        [Theory, DisplayName("Deve falhar sem truncar quando uma linha excede o limite")]
        [InlineData("Aplicacao.Nome")]
        [InlineData("Aplicacao.Sigla")]
        [InlineData("Aplicacao.GrupoGitLabCaminho")]
        [InlineData("PapelAplicacao.Usuario")]
        [InlineData("Destino.Nome")]
        public async Task Migration_FalhaSemTruncar(string alvo)
        {
            await using var c = await BancoNovoAsync("a1b_falha_" + alvo.Replace('.', '_').ToLowerInvariant());
            var migrador = Migrador(c, out var ctx);
            await using var _ = ctx;
            await migrador.MigrateAsync(MigracaoAnterior, Ct);
            string V(string a, int n) => alvo == a ? new string('x', n + 1) : "ok";
            await SemearAsync(c, V("Aplicacao.Nome", 120), V("Aplicacao.Sigla", 20), V("Aplicacao.GrupoGitLabCaminho", 255), V("PapelAplicacao.Usuario", 100), V("Destino.Nome", 100));

            var migrar = async () => await migrador.MigrateAsync(null, Ct);
            await migrar.Should().ThrowAsync<PostgresException>();

            var (tabela, coluna, limite) = Colunas.Single(x => $"{x.Tabela}.{x.Coluna}" == alvo);
            (await Escalar(c, $"select length(\"{coluna}\") from esteira.\"{tabela}\"")).Should().Be(limite + 1);
        }

        [Fact, DisplayName("Deve ter varchar(N) nas cinco colunas do banco migrado")]
        public async Task Colunas_SaoVarchar()
        {
            await using var conexao = new NpgsqlConnection(infra.ConnectionString);
            await conexao.OpenAsync(Ct);
            foreach (var (tabela, coluna, limite) in Colunas)
            {
                await using var cmd = new NpgsqlCommand(
                    "select data_type, character_maximum_length from information_schema.columns where table_schema='esteira' and table_name=@t and column_name=@c", conexao);
                cmd.Parameters.AddWithValue("t", tabela);
                cmd.Parameters.AddWithValue("c", coluna);
                await using var r = await cmd.ExecuteReaderAsync(Ct);
                (await r.ReadAsync(Ct)).Should().BeTrue();
                (r.GetString(0), r.IsDBNull(1) ? 0 : r.GetInt32(1)).Should().Be(("character varying", limite), $"{tabela}.{coluna}");
            }
        }

        [Fact, DisplayName("Deve mapear no modelo as mesmas constantes de limite das entidades")]
        public void Modelo_UsaConstantes()
        {
            AplicacaoEntity.MaxNome.Should().Be(120);
            AplicacaoEntity.MaxSigla.Should().Be(20);
            AplicacaoEntity.MaxGrupoGitLabCaminho.Should().Be(255);
            PapelAplicacaoEntity.MaxUsuario.Should().Be(100);
            DestinoEntity.MaxNome.Should().Be(100);

            var opcoes = new DbContextOptionsBuilder<EsteiraContext>().UsarPostgres(infra.ConnectionString).Options;
            using var ctx = new EsteiraContext(opcoes, new SemDespacho());
            int? Max<T>(string p) => ctx.Model.FindEntityType(typeof(T))!.FindProperty(p)!.GetMaxLength();
            Max<AplicacaoEntity>("Nome").Should().Be(AplicacaoEntity.MaxNome);
            Max<AplicacaoEntity>("Sigla").Should().Be(AplicacaoEntity.MaxSigla);
            Max<AplicacaoEntity>("GrupoGitLabCaminho").Should().Be(AplicacaoEntity.MaxGrupoGitLabCaminho);
            Max<PapelAplicacaoEntity>("Usuario").Should().Be(PapelAplicacaoEntity.MaxUsuario);
            Max<DestinoEntity>("Nome").Should().Be(DestinoEntity.MaxNome);
        }
    }
}
