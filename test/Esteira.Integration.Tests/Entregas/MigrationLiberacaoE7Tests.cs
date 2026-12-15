using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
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
    // E7.1 (spec 09, "Dados"): migration expand-only, índices únicos, check de Ambiente, xmin como token, repositório e flag Features:E7.
    [Trait("Fatia", "E7")]
    public class MigrationLiberacaoE7Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static DateTime T0 => CenarioDeEntrega.T0;

        private static Migration Migracao()
            => (Migration)Activator.CreateInstance(
                typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Liberacao_E7" && typeof(Migration).IsAssignableFrom(t)))!;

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

        private static async Task<PostgresException> Violacao(EsteiraContext ctx)
        {
            var salvar = async () => await ctx.SaveChangesAsync(Ct);
            return (await salvar.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which;
        }

        [Fact, DisplayName("Expand-only: só cria tabelas/índices e adiciona colunas anuláveis; nada de drop, rename nem not-null sem default")]
        public void ExpandOnly()
        {
            var operacoes = Migracao().UpOperations;

            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation || o is AddColumnOperation);
            operacoes.OfType<AddColumnOperation>().Select(c => $"{c.Table}.{c.Name}")
                .Should().BeEquivalentTo("Entrega.LiberacaoDecididaEm", "Entrega.LiberacaoDecididaPorSub", "NotaDeEntrega.TravadaEm");
            operacoes.OfType<AddColumnOperation>().Should().OnlyContain(c => c.IsNullable);
            operacoes.OfType<CreateTableOperation>().Select(t => t.Name).Should().BeEquivalentTo("FlagDoAmbiente", "LiberacaoDaFatia", "DivergenciaDeFlag");
        }

        [Fact, DisplayName("Tabelas, colunas novas e índices únicos existem (o da divergência é filtrado pelas abertas)")]
        public async Task EstruturaNoBanco()
        {
            (await Consulta("select table_name from information_schema.tables where table_schema='esteira' and table_name in ('FlagDoAmbiente','LiberacaoDaFatia','DivergenciaDeFlag')"))
                .Should().BeEquivalentTo("FlagDoAmbiente", "LiberacaoDaFatia", "DivergenciaDeFlag");
            (await Consulta("select table_name || '.' || column_name || ':' || is_nullable from information_schema.columns where table_schema='esteira' and ((table_name='Entrega' and column_name in ('LiberacaoDecididaEm','LiberacaoDecididaPorSub')) or (table_name='NotaDeEntrega' and column_name='TravadaEm'))"))
                .Should().BeEquivalentTo("Entrega.LiberacaoDecididaEm:YES", "Entrega.LiberacaoDecididaPorSub:YES", "NotaDeEntrega.TravadaEm:YES");

            (await Consulta("select indexdef from pg_indexes where schemaname='esteira' and tablename='FlagDoAmbiente' and indexdef like 'CREATE UNIQUE%'"))
                .Should().Contain(d => d.Contains("(\"ProjetoId\", \"Ambiente\", \"CodigoFatia\")"));
            (await Consulta("select indexdef from pg_indexes where schemaname='esteira' and tablename='LiberacaoDaFatia' and indexdef like 'CREATE UNIQUE%'"))
                .Should().Contain(d => d.Contains("(\"AplicacaoId\", \"CodigoFatia\")"));
            (await Consulta("select indexdef from pg_indexes where schemaname='esteira' and tablename='DivergenciaDeFlag' and indexdef like 'CREATE UNIQUE%'"))
                .Should().Contain(d => d.Contains("(\"ProjetoId\", \"Ambiente\", \"CodigoFatia\")") && d.Contains("\"ResolvidaEm\" IS NULL"));
        }

        [Fact, DisplayName("O banco recusa o segundo flag do mesmo Projeto, Ambiente e Fatia, e a segunda Liberação da mesma Aplicação e Fatia")]
        public async Task IndicesUnicosRecusam()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var projetoId = c.Projetos[0].Id;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(FlagDoAmbienteEntity.Criar(projetoId, "B2", true, "s", T0));
                ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B2", false, T0));
                await ctx.SaveChangesAsync(Ct);
            }

            await using var a = ContextoDoCadastro.Novo(infra);
            a.Add(FlagDoAmbienteEntity.Criar(projetoId, "B2", false, "s", T0));
            (await Violacao(a)).SqlState.Should().Be("23505");

            await using var b = ContextoDoCadastro.Novo(infra);
            b.Add(LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B2", true, T0));
            (await Violacao(b)).SqlState.Should().Be("23505");
        }

        [Fact, DisplayName("Divergência: no máximo uma aberta por Projeto, Ambiente e Fatia; resolvida, abre outra")]
        public async Task DivergenciaUmaAberta()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var projetoId = c.Projetos[0].Id;
            var primeira = DivergenciaDeFlagEntity.Criar(projetoId, "B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado, T0);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(primeira);
                await ctx.SaveChangesAsync(Ct);
            }

            await using (var dupla = ContextoDoCadastro.Novo(infra))
            {
                dupla.Add(DivergenciaDeFlagEntity.Criar(projetoId, "B2", ValorDoFlag.Ligado, ValorDoFlag.Ausente, T0));
                (await Violacao(dupla)).SqlState.Should().Be("23505");
            }

            await using var depois = ContextoDoCadastro.Novo(infra);
            var aberta = await depois.Set<DivergenciaDeFlagEntity>().SingleAsync(d => d.ProjetoId == projetoId, Ct);
            aberta.Resolver(T0.AddMinutes(1));
            depois.Add(DivergenciaDeFlagEntity.Criar(projetoId, "B2", ValorDoFlag.Ligado, ValorDoFlag.Ausente, T0.AddMinutes(2)));
            await depois.SaveChangesAsync(Ct);
        }

        [Fact, DisplayName("O banco só aceita o Ambiente producao no flag e na divergência (check)")]
        public async Task SoProducao()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using var ctx = ContextoDoCadastro.Novo(infra);

            var insert = async () => await ctx.Database.ExecuteSqlRawAsync(
                $"INSERT INTO esteira.\"FlagDoAmbiente\" (\"ProjetoId\",\"Ambiente\",\"CodigoFatia\",\"Ligado\",\"Estado\",\"AtualizadoEm\",\"PublicId\") VALUES ({c.Projetos[0].Id},'hml','B2',true,'aplicado',now(),gen_random_uuid())", Ct);

            (await insert.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23514");
        }

        [Fact, DisplayName("Dois comandos sobre o mesmo flag lidos juntos: o segundo dá DbUpdateConcurrencyException (xmin)")]
        public async Task XminEhToken()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var projetoId = c.Projetos[0].Id;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var f = FlagDoAmbienteEntity.Criar(projetoId, "B2", true, "s", T0);
                f.MarcarAplicado(T0);
                ctx.Add(f);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var a = ContextoDoCadastro.Novo(infra);
            await using var b = ContextoDoCadastro.Novo(infra);
            var fa = await a.Set<FlagDoAmbienteEntity>().SingleAsync(f => f.ProjetoId == projetoId, Ct);
            var fb = await b.Set<FlagDoAmbienteEntity>().SingleAsync(f => f.ProjetoId == projetoId, Ct);
            fa.Desligar("s1", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            fb.Reaplicar("s2", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            await a.SaveChangesAsync(Ct);
            var segunda = async () => await b.SaveChangesAsync(Ct);
            await segunda.Should().ThrowAsync<DbUpdateConcurrencyException>();
        }

        [Fact, DisplayName("Round-trip em texto kebab-case: Estado do flag, Estado da Liberação, valores da divergência e tipos novos da Ação do bot")]
        public async Task RoundTrip()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var projetoId = c.Projetos[0].Id;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(FlagDoAmbienteEntity.Criar(projetoId, "B2", true, "s", T0));
                ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B3", true, T0));
                ctx.Add(DivergenciaDeFlagEntity.Criar(projetoId, "B2", ValorDoFlag.Ligado, ValorDoFlag.Ausente, T0));
                ctx.Add(AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, projetoId, c.Fluxo().Id, TipoAcaoBot.AplicarFlags, AmbienteDeploy.Producao, 0, c.Pessoa.Id, T0, "B2").Value);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            (await leitura.Database.SqlQuery<string>($"SELECT \"Estado\" AS \"Value\" FROM esteira.\"FlagDoAmbiente\" WHERE \"ProjetoId\" = {projetoId}").SingleAsync(Ct)).Should().Be("aplicando");
            (await leitura.Database.SqlQuery<string>($"SELECT \"Estado\" AS \"Value\" FROM esteira.\"LiberacaoDaFatia\" WHERE \"AplicacaoId\" = {c.Aplicacao.Id}").SingleAsync(Ct)).Should().Be("liberada");
            (await leitura.Database.SqlQuery<string>($"SELECT \"Real\" AS \"Value\" FROM esteira.\"DivergenciaDeFlag\" WHERE \"ProjetoId\" = {projetoId}").SingleAsync(Ct)).Should().Be("ausente");
            (await leitura.Database.SqlQuery<string>($"SELECT \"Tipo\" AS \"Value\" FROM esteira.\"AcaoBot\" WHERE \"ProjetoId\" = {projetoId}").SingleAsync(Ct)).Should().Be("aplicar-flags");

            var flag = await leitura.Set<FlagDoAmbienteEntity>().SingleAsync(f => f.ProjetoId == projetoId, Ct);
            (flag.Ambiente, flag.CodigoFatia, flag.Estado, flag.Ligado).Should().Be((AmbienteDeploy.Producao, "B2", EstadoDoFlag.Aplicando, true));
        }

        [Fact, DisplayName("Entrega.LiberacaoDecididaEm/PorSub e NotaDeEntrega.TravadaEm fazem round-trip")]
        public async Task CamposNovosDeEntregaENota()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            foreach (var f in c.Entrega.Fluxos)
            {
                f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0).IsSuccess.Should().BeTrue();
                f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            }
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var entrega = await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(c.Entrega.PublicId, Ct);
                foreach (var f in entrega!.Fluxos)
                {
                    f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0).IsSuccess.Should().BeTrue();
                    f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                }
                entrega.RegistrarDecisaoDeLiberacao("sub-negocio", T0.AddHours(1)).IsSuccess.Should().BeTrue();
                var nota = NotaDeEntregaEntity.Criar(entrega.Fluxos[0].Id, "B2", "t", "x", T0).Value;
                nota.Travar(T0.AddHours(1));
                ctx.Add(nota);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var lida = await leitura.Set<EntregaEntity>().SingleAsync(e => e.PublicId == c.Entrega.PublicId, Ct);
            (lida.LiberacaoDecididaEm, lida.LiberacaoDecididaPorSub).Should().Be((T0.AddHours(1), "sub-negocio"));
            (await leitura.Set<NotaDeEntregaEntity>().SingleAsync(n => n.FluxoId == c.Fluxo().Id, Ct)).TravadaEm.Should().Be(T0.AddHours(1));
        }

        [Fact, DisplayName("Repositório: ListarFlagsDeProducaoAsync só devolve as linhas do Projeto e ObterEntregaAsync traz Fluxos, Fatias e Etapas")]
        public async Task Repositorio()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, projetos: 2);
            var (p0, p1) = (c.Projetos[0].Id, c.Projetos[1].Id);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(FlagDoAmbienteEntity.Criar(p0, "B3", true, "s", T0));
                ctx.Add(FlagDoAmbienteEntity.Criar(p0, "B2", false, "s", T0));
                ctx.Add(FlagDoAmbienteEntity.Criar(p1, "B9", true, "s", T0));
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var repo = new LiberacaoRepositorio(leitura);

            (await repo.ListarFlagsDeProducaoAsync(p0, Ct)).Should().BeEquivalentTo([new FlagDeProducao("B2", false), new FlagDeProducao("B3", true)]);

            var entrega = await repo.ObterEntregaAsync(c.Entrega.Id, Ct);
            entrega!.Fluxos.Should().HaveCount(2);
            entrega.Fluxos.Should().OnlyContain(f => f.Fatias.Count == 2 && f.Etapas.Count == 4);

            (await repo.ObterAsync(c.Aplicacao.Id, "b2", Ct)).Should().BeNull();
            await repo.AdicionarAsync(LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B2", false, T0), Ct);
            await leitura.SaveChangesAsync(Ct);
            (await repo.ObterAsync(c.Aplicacao.Id, "b2", Ct))!.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("Features:E7 sem Features:E4 ligada continua desligada")]
        public void FlagExigeE4()
            => new OpcoesDaOrquestracao(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Features:E7"] = "true" }).Build()).E7Ligada.Should().BeFalse();

        [Theory, DisplayName("Features:E7 só liga com true; ausente = desligado")]
        [InlineData("true", true)]
        [InlineData("false", false)]
        [InlineData("talvez", false)]
        [InlineData(null, false)]
        public void Flag(string? valor, bool esperado)
        {
            var dados = new Dictionary<string, string?> { ["Features:E4"] = "true" };
            if (valor is not null) dados["Features:E7"] = valor;
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(dados).Build();

            new OpcoesDaOrquestracao(cfg).E7Ligada.Should().Be(esperado);
        }
    }
}
