using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Excecoes;

namespace Esteira.Domain.Tests.Excecoes
{
    // E2b (spec 04-excecoes.md, "Dados" e "Domínio"): critérios 1, 2, 3, 4, 5 e 11.
    [Trait("Fatia", "E2b")]
    public class ExcecaoTests
    {
        private static readonly DateTime T0 = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static readonly DateOnly Hoje = new(2026, 11, 29);
        private static readonly string Motivo20 = new('m', 20);
        private static readonly string Motivo10 = new('d', 10);
        private static readonly PessoaDaExcecao Ana = new("sub-ana", "Ana");
        private static readonly PessoaDaExcecao Beto = new("sub-beto", "Beto");

        private static NovoPedidoDeExcecao Pedido(
            TipoExcecao tipo = TipoExcecao.RiscoAceito, int dias = 30, IReadOnlyList<AmbienteDeploy>? ambientes = null,
            string? motivo = null, string chave = "opengrep:csharp.sqli", string titulo = "SQL injection", string fonte = "opengrep",
            string? regra = "csharp.sqli", SeveridadeAchado sev = SeveridadeAchado.Alta)
            => new(7, chave, titulo, fonte, regra, sev, tipo, ambientes ?? [AmbienteDeploy.Qa], Hoje.AddDays(dias), motivo ?? Motivo20, null, null, null);

        private static ExcecaoEntity Pendente(PessoaDaExcecao? por = null)
            => ExcecaoEntity.Pedir(Pedido(), por ?? Ana, T0).Value;

        private static ExcecaoEntity Ativa()
        {
            var e = Pendente();
            e.Aprovar(Beto, false, null, T0.AddHours(1)).IsSuccess.Should().BeTrue();
            return e;
        }

        [Fact, DisplayName("Pedir válido grava pendente com a cópia do Achado e quem pediu (1)")]
        public void PedirValido()
        {
            var r = ExcecaoEntity.Pedir(Pedido(ambientes: [AmbienteDeploy.Qa, AmbienteDeploy.Producao]), Ana, T0);

            r.IsSuccess.Should().BeTrue();
            var e = r.Value;
            e.Estado.Should().Be(EstadoExcecao.Pendente);
            e.Origem.Should().Be(OrigemExcecao.Pedido);
            e.AplicacaoId.Should().Be(7);
            e.ChaveDoTipo.Should().Be("opengrep:csharp.sqli");
            e.AchadoSeveridade.Should().Be(SeveridadeAchado.Alta);
            e.Ambientes.Should().Equal(AmbienteDeploy.Qa, AmbienteDeploy.Producao);
            e.ValidaAte.Should().Be(Hoje.AddDays(30));
            e.PedidaPorSub.Should().Be("sub-ana");
            e.PedidaPorNome.Should().Be("Ana");
            e.PedidaEm.Should().Be(T0);
            e.DecididaEm.Should().BeNull();
            e.Autoaprovacao.Should().BeFalse();
        }

        [Theory, DisplayName("Prazo máximo por tipo: 180 dias no falso-positivo e 90 no risco-aceito são aceitos (2)")]
        [InlineData(TipoExcecao.FalsoPositivo, 180)]
        [InlineData(TipoExcecao.RiscoAceito, 90)]
        [InlineData(TipoExcecao.RiscoAceito, 1)]
        public void PrazoNoLimite(TipoExcecao tipo, int dias)
            => ExcecaoEntity.Pedir(Pedido(tipo, dias), Ana, T0).IsSuccess.Should().BeTrue();

        [Theory, DisplayName("Prazo acima do máximo do tipo, hoje ou passado é recusado como corpo inválido (2)")]
        [InlineData(TipoExcecao.FalsoPositivo, 181)]
        [InlineData(TipoExcecao.RiscoAceito, 91)]
        [InlineData(TipoExcecao.RiscoAceito, 0)]
        [InlineData(TipoExcecao.RiscoAceito, -3)]
        public void PrazoInvalido(TipoExcecao tipo, int dias)
            => ExcecaoEntity.Pedir(Pedido(tipo, dias), Ana, T0).Errors.Should().ContainSingle().Which.Code.Should().Be("excecao.corpo-invalido");

        [Fact, DisplayName("Tipo indefinido, sem Ambiente, Ambiente repetido ou indefinido é recusado (2)")]
        public void TipoEAmbientes()
        {
            ExcecaoEntity.Pedir(Pedido((TipoExcecao)99), Ana, T0).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
            ExcecaoEntity.Pedir(Pedido(ambientes: []), Ana, T0).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
            ExcecaoEntity.Pedir(Pedido(ambientes: [AmbienteDeploy.Qa, AmbienteDeploy.Qa]), Ana, T0).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
            ExcecaoEntity.Pedir(Pedido(ambientes: [(AmbienteDeploy)99]), Ana, T0).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
        }

        [Theory, DisplayName("Motivo fora de 20 a 2000 caracteres é recusado; os limites passam (2)")]
        [InlineData(19, false)]
        [InlineData(20, true)]
        [InlineData(2000, true)]
        [InlineData(2001, false)]
        public void Motivo(int tamanho, bool valido)
            => ExcecaoEntity.Pedir(Pedido(motivo: new string('x', tamanho)), Ana, T0).IsSuccess.Should().Be(valido);

        [Fact, DisplayName("Tamanhos do Achado copiado e da chave são limitados e o erro não repete o texto (2)")]
        public void TamanhosDoAchado()
        {
            ExcecaoEntity.Pedir(Pedido(titulo: ""), Ana, T0).IsSuccess.Should().BeFalse();
            ExcecaoEntity.Pedir(Pedido(titulo: new string('t', 301)), Ana, T0).IsSuccess.Should().BeFalse();
            ExcecaoEntity.Pedir(Pedido(fonte: new string('f', 65)), Ana, T0).IsSuccess.Should().BeFalse();
            ExcecaoEntity.Pedir(Pedido(regra: new string('r', 201)), Ana, T0).IsSuccess.Should().BeFalse();
            ExcecaoEntity.Pedir(Pedido(chave: new string('c', 301)), Ana, T0).IsSuccess.Should().BeFalse();
            ExcecaoEntity.Pedir(Pedido(chave: ""), Ana, T0).IsSuccess.Should().BeFalse();
            ExcecaoEntity.Pedir(Pedido(sev: SeveridadeAchado.Info), Ana, T0).IsSuccess.Should().BeFalse();
            ExcecaoEntity.Pedir(Pedido(titulo: new string('t', 300), fonte: new string('f', 64), regra: new string('r', 200), chave: new string('c', 300)), Ana, T0)
                .IsSuccess.Should().BeTrue();
            ExcecaoEntity.Pedir(Pedido(titulo: "<script>x</script>"), Ana, T0).Value.AchadoTitulo.Should().Be("<script>x</script>");
            var r = ExcecaoEntity.Pedir(Pedido(titulo: new string('T', 301)), Ana, T0);
            r.Errors.Single().Message.Should().NotContain("TTTT");
        }

        [Fact, DisplayName("Aprovar pendente de outra pessoa ativa e grava quem decidiu e quando (3)")]
        public void AprovaOutraPessoa()
        {
            var e = Pendente();

            e.Aprovar(Beto, false, null, T0.AddHours(2)).IsSuccess.Should().BeTrue();

            e.Estado.Should().Be(EstadoExcecao.Ativa);
            e.DecididaPorSub.Should().Be("sub-beto");
            e.DecididaPorNome.Should().Be("Beto");
            e.DecididaEm.Should().Be(T0.AddHours(2));
            e.Autoaprovacao.Should().BeFalse();
            e.MotivoDaDecisao.Should().BeNull();
        }

        [Fact, DisplayName("Quem pediu e não é MOR não aprova a própria: autoaprovacao-nao-permitida e nada muda (3)")]
        public void AutoaprovacaoSemMor()
        {
            var e = Pendente();

            var r = e.Aprovar(Ana, false, Motivo10, T0.AddHours(1));

            r.Errors.Single().Code.Should().Be("excecao.autoaprovacao-nao-permitida");
            e.Estado.Should().Be(EstadoExcecao.Pendente);
            e.DecididaEm.Should().BeNull();
        }

        [Fact, DisplayName("MOR aprova a própria com motivo >= 10: ativa e marcada como autoaprovação (4)")]
        public void AutoaprovacaoDoMor()
        {
            var e = Pendente();

            e.Aprovar(Ana, true, Motivo10, T0.AddHours(1)).IsSuccess.Should().BeTrue();

            e.Estado.Should().Be(EstadoExcecao.Ativa);
            e.Autoaprovacao.Should().BeTrue();
            e.MotivoDaDecisao.Should().Be(Motivo10);
        }

        [Theory, DisplayName("MOR sem motivo ou com motivo curto não se autoaprova (4)")]
        [InlineData(null)]
        [InlineData("curto")]
        [InlineData("         ")]
        public void AutoaprovacaoExigeMotivo(string? motivo)
        {
            var e = Pendente();

            e.Aprovar(Ana, true, motivo, T0.AddHours(1)).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
            e.Estado.Should().Be(EstadoExcecao.Pendente);
            e.Autoaprovacao.Should().BeFalse();
        }

        [Fact, DisplayName("MOR que aprova a de outra pessoa não é autoaprovação (4)")]
        public void MorAprovaDeOutro()
        {
            var e = Pendente();
            e.Aprovar(Beto, true, null, T0.AddHours(1)).IsSuccess.Should().BeTrue();
            e.Autoaprovacao.Should().BeFalse();
        }

        [Fact, DisplayName("Reprovar pendente exige motivo >= 10 e encerra como reprovada (5)")]
        public void Reprova()
        {
            var e = Pendente();
            e.Reprovar(Beto, "curto", T0.AddHours(1)).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
            e.Estado.Should().Be(EstadoExcecao.Pendente);

            e.Reprovar(Beto, Motivo10, T0.AddHours(1)).IsSuccess.Should().BeTrue();

            e.Estado.Should().Be(EstadoExcecao.Reprovada);
            e.MotivoDaDecisao.Should().Be(Motivo10);
            e.DecididaPorSub.Should().Be("sub-beto");
            e.DecididaEm.Should().Be(T0.AddHours(1));
        }

        [Fact, DisplayName("Revogar ativa vigente exige motivo >= 10 e encerra como revogada (5)")]
        public void Revoga()
        {
            var e = Ativa();
            e.Revogar(Beto, "curto", T0.AddDays(2)).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
            e.Estado.Should().Be(EstadoExcecao.Ativa);

            e.Revogar(Beto, Motivo10, T0.AddDays(2)).IsSuccess.Should().BeTrue();

            e.Estado.Should().Be(EstadoExcecao.Revogada);
            e.MotivoDaDecisao.Should().Be(Motivo10);
            e.DecididaEm.Should().Be(T0.AddDays(2));
        }

        [Fact, DisplayName("Revogar ativa já vencida é recusado com estado-invalido (5)")]
        public void RevogarVencida()
        {
            var e = Ativa();
            var r = e.Revogar(Beto, Motivo10, T0.AddDays(31));

            r.Errors.Single().Code.Should().Be("excecao.estado-invalido");
            e.Estado.Should().Be(EstadoExcecao.Ativa);
        }

        [Fact, DisplayName("Quem pediu cancela o próprio pedido pendente; outra pessoa não cancela (5)")]
        public void Cancela()
        {
            var e = Pendente();
            e.Cancelar(Beto, T0.AddHours(1)).Errors.Single().Code.Should().Be("excecao.sem-permissao");
            e.Estado.Should().Be(EstadoExcecao.Pendente);

            e.Cancelar(Ana, T0.AddHours(1)).IsSuccess.Should().BeTrue();

            e.Estado.Should().Be(EstadoExcecao.Cancelada);
        }

        [Fact, DisplayName("Transições fora da tabela voltam estado-invalido e não alteram a Exceção (5)")]
        public void TransicoesInvalidas()
        {
            var ativa = Ativa();
            ativa.Aprovar(Ana, true, Motivo10, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
            ativa.Reprovar(Beto, Motivo10, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
            ativa.Cancelar(Ana, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
            ativa.Estado.Should().Be(EstadoExcecao.Ativa);

            var pendente = Pendente();
            pendente.Revogar(Beto, Motivo10, T0.AddHours(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
            pendente.Estado.Should().Be(EstadoExcecao.Pendente);

            foreach (var encerrar in new Action<ExcecaoEntity>[]
                     {
                         x => x.Reprovar(Beto, Motivo10, T0.AddHours(1)),
                         x => { x.Aprovar(Beto, false, null, T0.AddHours(1)); x.Revogar(Beto, Motivo10, T0.AddHours(2)); },
                         x => x.Cancelar(Ana, T0.AddHours(1)),
                     })
            {
                var e = Pendente();
                encerrar(e);
                var estado = e.Estado;
                e.Aprovar(Beto, false, null, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
                e.Reprovar(Beto, Motivo10, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
                e.Revogar(Beto, Motivo10, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
                e.Cancelar(Ana, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
                e.Estado.Should().Be(estado);
            }
        }

        [Fact, DisplayName("Renovar ativa vigente cria pedido pendente ligado a ela; a antiga segue ativa (11)")]
        public void RenovaVigente()
        {
            var antiga = Ativa();
            antiga.Id = 55;

            var r = antiga.Renovar(Ana, TipoExcecao.RiscoAceito, [AmbienteDeploy.Qa, AmbienteDeploy.Hml], Hoje.AddDays(60), Motivo20, T0.AddDays(5));

            r.IsSuccess.Should().BeTrue();
            var nova = r.Value;
            nova.Estado.Should().Be(EstadoExcecao.Pendente);
            nova.RenovaId.Should().Be(55);
            nova.AplicacaoId.Should().Be(antiga.AplicacaoId);
            nova.ChaveDoTipo.Should().Be(antiga.ChaveDoTipo);
            nova.AchadoTitulo.Should().Be(antiga.AchadoTitulo);
            nova.Ambientes.Should().Equal(AmbienteDeploy.Qa, AmbienteDeploy.Hml);
            antiga.Estado.Should().Be(EstadoExcecao.Ativa);
            antiga.Vigente(Hoje.AddDays(5), AmbienteDeploy.Qa).Should().BeTrue();
        }

        [Fact, DisplayName("Renovar ativa vencida vale; o prazo novo conta a partir de hoje (11)")]
        public void RenovaVencida()
        {
            var antiga = Ativa();
            antiga.Id = 55;
            var depois = T0.AddDays(40);

            antiga.Renovar(Ana, TipoExcecao.RiscoAceito, [AmbienteDeploy.Qa], Hoje.AddDays(40 + 90), Motivo20, depois).IsSuccess.Should().BeTrue();
            antiga.Renovar(Ana, TipoExcecao.RiscoAceito, [AmbienteDeploy.Qa], Hoje.AddDays(40 + 91), Motivo20, depois).Errors.Single().Code.Should().Be("excecao.corpo-invalido");
        }

        [Fact, DisplayName("Renovar pendente, reprovada, revogada ou cancelada é estado-invalido (11)")]
        public void RenovaSoAtiva()
        {
            var pendente = Pendente();
            pendente.Renovar(Ana, TipoExcecao.RiscoAceito, [AmbienteDeploy.Qa], Hoje.AddDays(10), Motivo20, T0).Errors.Single().Code.Should().Be("excecao.estado-invalido");

            var revogada = Ativa();
            revogada.Revogar(Beto, Motivo10, T0.AddDays(1));
            revogada.Renovar(Ana, TipoExcecao.RiscoAceito, [AmbienteDeploy.Qa], Hoje.AddDays(10), Motivo20, T0.AddDays(1)).Errors.Single().Code.Should().Be("excecao.estado-invalido");
        }

        [Theory, DisplayName("Vigente: ativa, ValidaAte >= hoje (inclusive) e Ambiente marcado; só isso cobre")]
        [InlineData(0, "qa", true)]
        [InlineData(29, "qa", true)]
        [InlineData(30, "qa", true)]
        [InlineData(31, "qa", false)]
        [InlineData(5, "hml", false)]
        [InlineData(5, "producao", true)]
        public void Vigente(int diasDepois, string ambiente, bool esperado)
        {
            var e = ExcecaoEntity.Pedir(Pedido(ambientes: [AmbienteDeploy.Qa, AmbienteDeploy.Producao]), Ana, T0).Value;
            e.Aprovar(Beto, false, null, T0).IsSuccess.Should().BeTrue();
            var amb = ambiente == "qa" ? AmbienteDeploy.Qa : ambiente == "hml" ? AmbienteDeploy.Hml : AmbienteDeploy.Producao;

            e.Vigente(Hoje.AddDays(diasDepois), amb).Should().Be(esperado);
        }

        [Fact, DisplayName("Vigente é falso fora do estado ativa, mesmo dentro do prazo")]
        public void VigenteSoAtiva()
        {
            Pendente().Vigente(Hoje, AmbienteDeploy.Qa).Should().BeFalse();
            var revogada = Ativa();
            revogada.Revogar(Beto, Motivo10, T0.AddDays(1));
            revogada.Vigente(Hoje, AmbienteDeploy.Qa).Should().BeFalse();
        }
    }
}
