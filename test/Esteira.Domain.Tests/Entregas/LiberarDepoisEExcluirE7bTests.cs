using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7b.1 (spec 12, critérios 3, 4, 6, 10, 11): Liberar depois e Excluir no domínio da Liberação da Fatia.
    [Trait("Fatia", "E7b")]
    public class LiberarDepoisEExcluirE7bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime T1 = T0.AddDays(3);
        private const string Motivo = "Fatia não vai mais à produção";

        private static LiberacaoDaFatiaEntity Aguardando(bool semFlag = false) => LiberacaoDaFatiaEntity.Criar(7, 30, "b2", semFlag, T0);

        private static void Falha(Result r, string code, TipoErro tipo)
        {
            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be(code);
            r.Errors[0].Type.Should().Be(tipo);
        }

        [Fact, DisplayName("Criar grava CriadaEm; LiberadaDepois nasce false e exclusão vazia")]
        public void Criar()
        {
            var l = Aguardando();

            (l.CriadaEm, l.LiberadaDepois, l.ExcluidaEm, l.ExcluidaPorSub, l.ExcluidaPorNome, l.MotivoExclusao).Should().Be((T0, false, null, null, null, null));
        }

        [Fact, DisplayName("4: LiberarDepois leva aguardando a liberando com as marcas da decisão e LiberadaDepois=true")]
        public void LiberarDepois()
        {
            var l = Aguardando();

            l.LiberarDepois("sub-1", "Ana", T1, true, "urgente").IsSuccess.Should().BeTrue();

            (l.Estado, l.LiberadaDepois, l.DecididaEm, l.DecididaPorSub, l.DecididaPorNome, l.Autoaprovacao, l.MotivoAutoaprovacao)
                .Should().Be((EstadoLiberacao.Liberando, true, T1, "sub-1", "Ana", true, "urgente"));
        }

        [Fact, DisplayName("4: sem autoaprovação o motivo é descartado")]
        public void SemAutoaprovacao()
        {
            var l = Aguardando();
            l.LiberarDepois("sub-1", "Ana", T1, false, "x").IsSuccess.Should().BeTrue();
            (l.Autoaprovacao, l.MotivoAutoaprovacao).Should().Be((false, null));
        }

        [Theory, DisplayName("6: LiberarDepois fora de aguardando é 409 liberacao.fatia-nao-aguarda e não muda nada")]
        [InlineData(EstadoLiberacao.Liberando)]
        [InlineData(EstadoLiberacao.Liberada)]
        [InlineData(EstadoLiberacao.FalhaAoLiberar)]
        [InlineData(EstadoLiberacao.Excluida)]
        public void LiberarDepoisForaDeAguardando(EstadoLiberacao estado)
        {
            var l = EmEstado(estado);
            var antes = l.LiberadaDepois;

            Falha(l.LiberarDepois("sub-1", "Ana", T1), "liberacao.fatia-nao-aguarda", TipoErro.Conflict);
            (l.Estado, l.LiberadaDepois).Should().Be((estado, antes));
        }

        [Fact, DisplayName("6: LiberarDepois sem flag é 422 liberacao.fatia-invalida")]
        public void LiberarDepoisSemFlag()
        {
            var l = Aguardando(semFlag: true);
            Falha(l.LiberarDepois("sub-1", "Ana", T1), "liberacao.fatia-invalida", TipoErro.Failure);
        }

        [Fact, DisplayName("10: Excluir grava estado, motivo, quem e quando; PodeExcluir vale só aguardando com flag")]
        public void Excluir()
        {
            var l = Aguardando();
            l.PodeExcluir().IsSuccess.Should().BeTrue();

            l.Excluir("sub-1", "Ana", Motivo, T1).IsSuccess.Should().BeTrue();

            (l.Estado, l.ExcluidaEm, l.ExcluidaPorSub, l.ExcluidaPorNome, l.MotivoExclusao, l.LiberadaDepois)
                .Should().Be((EstadoLiberacao.Excluida, T1, "sub-1", "Ana", Motivo, false));
        }

        [Fact, DisplayName("10: Excluir duas vezes recusa a segunda com liberacao.fatia-nao-aguarda")]
        public void ExcluirDuasVezes()
        {
            var l = Aguardando();
            l.Excluir("sub-1", "Ana", Motivo, T1).IsSuccess.Should().BeTrue();
            Falha(l.Excluir("sub-2", "Bia", Motivo + "2", T1), "liberacao.fatia-nao-aguarda", TipoErro.Conflict);
            l.ExcluidaPorSub.Should().Be("sub-1");
        }

        [Theory, DisplayName("10: Excluir fora de aguardando é 409 liberacao.fatia-nao-aguarda")]
        [InlineData(EstadoLiberacao.Liberando)]
        [InlineData(EstadoLiberacao.Liberada)]
        [InlineData(EstadoLiberacao.FalhaAoLiberar)]
        public void ExcluirForaDeAguardando(EstadoLiberacao estado)
        {
            var l = EmEstado(estado);
            Falha(l.PodeExcluir(), "liberacao.fatia-nao-aguarda", TipoErro.Conflict);
            Falha(l.Excluir("sub-1", "Ana", Motivo, T1), "liberacao.fatia-nao-aguarda", TipoErro.Conflict);
            l.Estado.Should().Be(estado);
        }

        [Fact, DisplayName("10: Excluir sem flag é 422 liberacao.fatia-invalida")]
        public void ExcluirSemFlag()
        {
            var l = Aguardando(semFlag: true);
            Falha(l.Excluir("sub-1", "Ana", Motivo, T1), "liberacao.fatia-invalida", TipoErro.Failure);
        }

        [Theory, DisplayName("11: motivo ausente ou fora de 10-2000 é 400 exclusao.motivo-invalido")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("         ")]
        [InlineData("curto")]
        public void MotivoInvalido(string? motivo)
        {
            var l = Aguardando();
            Falha(l.Excluir("sub-1", "Ana", motivo!, T1), "exclusao.motivo-invalido", TipoErro.Validation);
            l.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("11: motivo de 2001 caracteres é recusado; 2000 passa")]
        public void MotivoLongo()
        {
            Falha(Aguardando().Excluir("sub-1", "Ana", new string('a', 2001), T1), "exclusao.motivo-invalido", TipoErro.Validation);
            Aguardando().Excluir("sub-1", "Ana", new string('a', 2000), T1).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("Excluida: Desligar e Reexecutar não a aceitam")]
        public void ExcluidaNaoVoltaAoMenu()
        {
            var l = Aguardando();
            l.Excluir("sub-1", "Ana", Motivo, T1);

            l.PodeSerDecidida.Should().BeFalse();
            l.Desligar().IsSuccess.Should().BeFalse();
            l.Reexecutar().IsSuccess.Should().BeFalse();
        }

        private static LiberacaoDaFatiaEntity EmEstado(EstadoLiberacao estado)
        {
            var l = Aguardando();
            switch (estado)
            {
                case EstadoLiberacao.Liberando: l.Decidir("s", "n", T1); break;
                case EstadoLiberacao.Liberada: l.Decidir("s", "n", T1); l.MarcarLiberada(T1); break;
                case EstadoLiberacao.FalhaAoLiberar: l.Decidir("s", "n", T1); l.MarcarFalhaAoLiberar(); break;
                case EstadoLiberacao.Excluida: l.Excluir("s", "n", Motivo, T1); break;
            }
            return l;
        }
    }
}
