using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Tests.Fatias
{
    // P2c.4, critério 12: `podeReabrir` com motivo, `decisao = reabrindo`, `emAndamento` e `podeReexecutar` da Ação reabrir.
    [Trait("Fatia", "P2c")]
    public class DerivadorReabrirTests
    {
        private static readonly AplicacaoNoPainel App = new(
            Guid.NewGuid(), "App", "APP", "g", 10, "g/ws",
            [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/api", 100), new ProjetoNoPainel(RepositorioFatia.Frontend, 2, "g/front", 200)]);

        private static AcessoAplicacao Acesso(params PapelAplicacao[] papeis) => new(false, papeis);

        private static MrDaGaveta Mr(RepositorioFatia repo, long iid, string estado) => new(repo, iid, "P2 — T", estado, "feature/p2", "success");

        private static FatiaLida Fatia(EstadoDaFatia estado, bool emCorrecao, params MrDaGaveta[] mrs) => new(
            "P2", "T", "—", true, [RepositorioFatia.Api, RepositorioFatia.Frontend], "alto", true, "specs/x.md", 7,
            new ResultadoDeEstado(estado, null, emCorrecao, false), false, new DetalheDaFatia(null, null, [], [], mrs));

        private static FatiaLida EmCorrecao() => Fatia(EstadoDaFatia.EmRevisao, true, Mr(RepositorioFatia.Api, 3, "closed"), Mr(RepositorioFatia.Frontend, 8, "closed"));

        private static AcaoNaFatia Acao(TipoAcaoBot tipo, EstadoAcaoBot estado, RepositorioFatia repo = RepositorioFatia.Api, long? iid = null, int minuto = 0)
            => new(Guid.NewGuid(), "P2", tipo, estado, repo == RepositorioFatia.Api ? 100 : 200, repo, iid ?? (repo == RepositorioFatia.Api ? 3 : 8),
                "Ana", new DateTime(2026, 11, 23, 10, minuto, 0, DateTimeKind.Utc), new DateTime(2026, 11, 23, 10, 5, 0, DateTimeKind.Utc),
                estado == EstadoAcaoBot.Falhou ? "gitlab.indisponivel" : null, null);

        private static RevisaoDaFatia Derivar(AcessoAplicacao acesso, FatiaLida fatia, params AcaoNaFatia[] acoes)
            => DerivadorDeRevisao.Derivar(acesso, App, fatia, acoes, null);

        [Fact]
        public void Em_correcao_com_papel_pode_reabrir_e_as_outras_decisoes_dizem_sem_mr_aberta()
        {
            var r = Derivar(Acesso(PapelAplicacao.AprovadorTecnico), EmCorrecao());

            r.Acoes.PodeReabrir.Should().Be(new PermissaoDaAcaoDto(true, null));
            r.Acoes.PodeAprovar.Motivo.Should().Be("sem-mr-aberta");
        }

        [Fact]
        public void Sem_papel_de_decisao_o_motivo_e_papel()
        {
            Derivar(Acesso(PapelAplicacao.Membro), EmCorrecao()).Acoes.PodeReabrir.Should().Be(new PermissaoDaAcaoDto(false, "papel"));
            Derivar(new AcessoAplicacao(true, []), EmCorrecao()).Acoes.PodeReabrir.Pode.Should().BeTrue();
        }

        [Fact]
        public void Fatia_com_mr_aberta_nao_esta_em_correcao_e_o_motivo_e_sem_mr_fechada()
        {
            var aberta = Fatia(EstadoDaFatia.EmRevisao, false, Mr(RepositorioFatia.Api, 3, "opened"));
            var correcaoMasAbertaNova = Fatia(EstadoDaFatia.EmRevisao, true, Mr(RepositorioFatia.Api, 3, "closed"), Mr(RepositorioFatia.Api, 4, "opened"));
            var mergeada = Fatia(EstadoDaFatia.EmRevisao, true, Mr(RepositorioFatia.Api, 3, "merged"));
            var fora = Fatia(EstadoDaFatia.EmExecucao, true, Mr(RepositorioFatia.Api, 3, "closed"));

            foreach (var f in new[] { aberta, correcaoMasAbertaNova, mergeada, fora })
                Derivar(new AcessoAplicacao(true, []), f).Acoes.PodeReabrir.Should().Be(new PermissaoDaAcaoDto(false, "sem-mr-fechada"));
        }

        [Theory]
        [InlineData(TipoAcaoBot.Reabrir, EstadoAcaoBot.Pedida)]
        [InlineData(TipoAcaoBot.Reabrir, EstadoAcaoBot.Executando)]
        public void Reabrir_viva_bloqueia_reabrir_e_a_decisao_vira_reabrindo(TipoAcaoBot tipo, EstadoAcaoBot estado)
        {
            var r = Derivar(Acesso(PapelAplicacao.AprovadorTecnico), EmCorrecao(), Acao(tipo, estado));

            r.Decisao.Should().Be("reabrindo");
            r.Acoes.PodeReabrir.Should().Be(new PermissaoDaAcaoDto(false, "decisao-em-andamento"));
        }

        [Fact]
        public void Aprovar_ou_reprovar_vivo_tambem_bloqueia_reabrir()
        {
            var r = Derivar(Acesso(PapelAplicacao.AprovadorTecnico), EmCorrecao(), Acao(TipoAcaoBot.Reprovar, EstadoAcaoBot.Pedida));

            r.Decisao.Should().Be("reprovando");
            r.Acoes.PodeReabrir.Motivo.Should().Be("decisao-em-andamento");
        }

        [Fact]
        public void Reabrir_viva_conta_em_andamento_para_aprovar_e_reprovar()
        {
            var aberta = Fatia(EstadoDaFatia.EmRevisao, false, Mr(RepositorioFatia.Api, 3, "opened"));

            var r = Derivar(Acesso(PapelAplicacao.AprovadorTecnico), aberta, Acao(TipoAcaoBot.Reabrir, EstadoAcaoBot.Executando));

            r.Acoes.PodeAprovar.Should().Be(new PermissaoDaAcaoDto(false, "decisao-em-andamento"));
            r.Acoes.PodeReprovar.Should().Be(new PermissaoDaAcaoDto(false, "decisao-em-andamento"));
        }

        [Fact]
        public void Reabrir_falhada_e_a_ultima_pode_reexecutar_com_a_mr_ainda_fechada()
        {
            var r = Derivar(Acesso(PapelAplicacao.AprovadorTecnico), EmCorrecao(), Acao(TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou));

            r.Decisao.Should().Be("falhou");
            r.Acoes.PodeReabrir.Pode.Should().BeTrue();
            r.Lista.Single().PodeReexecutar.Should().Be(new PermissaoDaAcaoDto(true, null));
        }

        [Fact]
        public void Reexecutar_de_reabrir_sem_mr_fechada_tem_o_motivo_sem_mr_fechada()
        {
            var aberta = Fatia(EstadoDaFatia.EmRevisao, false, Mr(RepositorioFatia.Api, 3, "opened"));

            var r = Derivar(Acesso(PapelAplicacao.AprovadorTecnico), aberta, Acao(TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou));

            r.Lista.Single().PodeReexecutar.Should().Be(new PermissaoDaAcaoDto(false, "sem-mr-fechada"));
        }

        [Fact]
        public void Reexecutar_de_reabrir_papel_nao_ultima_e_decisao_em_andamento()
        {
            var falhada = Acao(TipoAcaoBot.Reabrir, EstadoAcaoBot.Falhou, minuto: 0);
            var nova = Acao(TipoAcaoBot.Reabrir, EstadoAcaoBot.Confirmada, minuto: 1);

            Derivar(Acesso(PapelAplicacao.Membro), EmCorrecao(), falhada).Lista.Single().PodeReexecutar.Motivo.Should().Be("papel");
            Derivar(Acesso(PapelAplicacao.AprovadorTecnico), EmCorrecao(), falhada, nova).Lista[0].PodeReexecutar.Motivo.Should().Be("nao-e-a-ultima");

            var outraViva = Acao(TipoAcaoBot.Reabrir, EstadoAcaoBot.Pedida, RepositorioFatia.Frontend, minuto: 2);
            Derivar(Acesso(PapelAplicacao.AprovadorTecnico), EmCorrecao(), falhada, outraViva).Lista[0].PodeReexecutar.Motivo.Should().Be("decisao-em-andamento");
        }
    }
}
