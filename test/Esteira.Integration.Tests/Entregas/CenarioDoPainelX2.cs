using Esteira.Data.Entregas;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // X2.3: massa de dados do painel (Aplicação com papel para `Sub`, Projetos, Entregas, ocupação e fila), gravada direto no banco.
    internal sealed class CenarioDoPainelX2(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        public string Sub { get; } = $"sub-x2-{Guid.NewGuid():N}";
        public AplicacaoEntity Aplicacao { get; private set; } = default!;
        public PessoaEntity Pessoa { get; private set; } = default!;

        public static async Task<CenarioDoPainelX2> CriarAsync(InfraestruturaFixture infra, string prefixo, bool comPapel = true, string nome = "App")
        {
            var c = new CenarioDoPainelX2(infra);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            c.Aplicacao = AplicacaoEntity.Criar($"{prefixo}|{nome}", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
            c.Pessoa = PessoaEntity.Criar(Guid.NewGuid().ToString(), "Fulano", "f@x.com", CenarioDeEntrega.T0);
            ctx.AddRange(c.Aplicacao, c.Pessoa);
            await ctx.SaveChangesAsync(Ct);
            if (comPapel)
                ctx.Add(PapelAplicacaoEntity.Criar(c.Aplicacao.Id, c.Sub, PapelAplicacao.Membro));
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        public async Task<ProjetoEntity> NovoProjetoAsync(string nome = "api")
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var projeto = ProjetoEntity.Criar(Aplicacao.Id, ContextoDoCadastro.IdUnico(), $"g/{nome}", nome, Stack.Dotnet);
            ctx.Add(projeto);
            await ctx.SaveChangesAsync(Ct);
            return projeto;
        }

        // Abre uma Entrega com um Fluxo por Projeto; devolve o PublicId da Entrega e o id do primeiro Fluxo.
        public async Task<(Guid EntregaId, long FluxoId)> NovaEntregaAsync(string? nome, DateTime abertaEm, params ProjetoEntity[] projetos)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var entrega = Montar(nome, abertaEm, projetos);
            await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
            await ctx.SaveChangesAsync(Ct);
            return (entrega.PublicId, entrega.Fluxos[0].Id);
        }

        // Muitas Entregas numa só gravação (volume do teste de consultas).
        public async Task NovasEntregasAsync(int quantidade, DateTime abertaEm, ProjetoEntity projeto)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            for (var i = 0; i < quantidade; i++)
                await new EntregaRepositorio(ctx).AdicionarAsync(Montar($"Entrega {i}", abertaEm.AddMinutes(i), [projeto]), Ct);
            await ctx.SaveChangesAsync(Ct);
        }

        private EntregaEntity Montar(string? nome, DateTime abertaEm, ProjetoEntity[] projetos)
            => EntregaEntity.Abrir(
                Aplicacao, Pessoa,
                [.. projetos.Select(p => new FluxoDaEntrega(p, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]))],
                abertaEm, nome).Value;

        public async Task EtapaAsync(long fluxoId, string etapa, string estado, DateTime em, string? codigoFalha = null)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await ctx.Database.ExecuteSqlRawAsync(
                "UPDATE esteira.\"EtapaFluxo\" SET \"Estado\" = {2}, \"AtualizadaEm\" = {3}, \"CodigoFalha\" = {4} WHERE \"FluxoId\" = {0} AND \"Etapa\" = {1}",
                [fluxoId, etapa, estado, em, codigoFalha!], Ct);
        }

        public async Task SuperarAsync(long fluxoId)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await ctx.Database.ExecuteSqlRawAsync("UPDATE esteira.\"Fluxo\" SET \"SuperadoEm\" = now() WHERE \"Id\" = {0}", [fluxoId], Ct);
        }

        // E6: Fluxo cancelado (a Entrega segue aberta).
        public async Task CancelarFluxoAsync(long fluxoId)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await ctx.Database.ExecuteSqlRawAsync("UPDATE esteira.\"Fluxo\" SET \"CanceladoEm\" = now(), \"CanceladoPorSub\" = 'sub-teste', \"CanceladoPorNome\" = 'Teste', "
                + "\"MotivoCancelamento\" = 'cancelado no teste', \"DestinoDoCodigo\" = 'reverter' WHERE \"Id\" = {0}", [fluxoId], Ct);
        }

        public async Task DecidirGateAsync(long fluxoId, AmbienteDeploy ambiente, DecisaoGate decisao, DateTime em, long pipeline)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            ctx.Add(DecisaoDoGateEntity.Criar(
                fluxoId, ambiente, MomentoDoGate.Gate, new AvaliacaoDoGate(decisao, new ContagemDeSeveridade(0, 0, 0, 0), null), pipeline, em));
            await ctx.SaveChangesAsync(Ct);
        }

        public async Task CancelarEntregaAsync(long fluxoId)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await ctx.Database.ExecuteSqlRawAsync(
                "UPDATE esteira.\"Entrega\" SET \"Situacao\" = 'cancelada' WHERE \"Id\" = (SELECT \"EntregaId\" FROM esteira.\"Fluxo\" WHERE \"Id\" = {0})",
                [fluxoId], Ct);
        }

        public async Task VersaoAsync(long fluxoId, string versao)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await ctx.Database.ExecuteSqlRawAsync("UPDATE esteira.\"Fluxo\" SET \"Versao\" = {1} WHERE \"Id\" = {0}", [fluxoId, versao], Ct);
        }

        public async Task OcuparAsync(ProjetoEntity projeto, AmbienteDeploy ambiente, long fluxoId)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            ctx.Add(OcupacaoAmbienteEntity.Reservar(null, projeto.Id, ambiente, fluxoId, DateTime.UtcNow).Value!);
            await ctx.SaveChangesAsync(Ct);
        }

        // Põe o Fluxo na fila do Ambiente (já ocupado por `ocupacao`).
        public async Task EnfileirarAsync(ProjetoEntity projeto, AmbienteDeploy ambiente, long ocupanteFluxoId, long fluxoId)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var ocupacao = await ctx.Set<OcupacaoAmbienteEntity>().SingleAsync(o => o.ProjetoId == projeto.Id && o.Ambiente == ambiente && o.FluxoId == ocupanteFluxoId, Ct);
            ctx.Add(FilaAmbienteEntity.Entrar(ocupacao, [], projeto.Id, ambiente, fluxoId, DateTime.UtcNow).Value!);
            await ctx.SaveChangesAsync(Ct);
        }
    }
}
