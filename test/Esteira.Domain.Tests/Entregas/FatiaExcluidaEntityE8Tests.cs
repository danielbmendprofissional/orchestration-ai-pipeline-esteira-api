using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E8.1 (spec 13, "Dados" e critérios 1 e 6): Excluir uma Fatia Pronta grava a FatiaExcluida de uma vez só.
    [Trait("Fatia", "E8")]
    public class FatiaExcluidaEntityE8Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        private const string Motivo = "Fatia não vai mais à produção";

        [Fact, DisplayName("1: Excluir grava código em maiúsculas, SemFlag, quem, quando e o motivo aparado; issue começa nula")]
        public void ExcluirGravaTudo()
        {
            var r = FatiaExcluidaEntity.Excluir(7, " b2 ", true, "sub-1", "Ana", $"  {Motivo}  ", T0);

            r.IsSuccess.Should().BeTrue();
            var f = r.Value;
            (f.AplicacaoId, f.CodigoFatia, f.SemFlag, f.ExcluidaPorSub, f.ExcluidaPorNome, f.MotivoExclusao, f.ExcluidaEm, f.IssueDeLimpezaNumero)
                .Should().Be((7L, "B2", true, "sub-1", "Ana", Motivo, T0, (long?)null));
        }

        [Theory, DisplayName("6: motivo ausente ou fora de 10 a 2000 caracteres recusa com exclusao.motivo-invalido")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("curto")]
        public void MotivoInvalido(string? motivo)
        {
            var r = FatiaExcluidaEntity.Excluir(7, "B2", false, "sub-1", "Ana", motivo!, T0);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("exclusao.motivo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Validation);
        }

        [Fact, DisplayName("6: motivo de 2001 caracteres recusa; 10 e 2000 passam")]
        public void LimitesDoMotivo()
        {
            FatiaExcluidaEntity.Excluir(7, "B2", false, "s", "Ana", new string('a', 2001), T0).IsSuccess.Should().BeFalse();
            FatiaExcluidaEntity.Excluir(7, "B2", false, "s", "Ana", new string('a', 10), T0).IsSuccess.Should().BeTrue();
            FatiaExcluidaEntity.Excluir(7, "B2", false, "s", "Ana", new string('a', 2000), T0).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("Quem excluiu sem sub é erro de programação")]
        public void SubObrigatorio()
        {
            var acao = () => FatiaExcluidaEntity.Excluir(7, "B2", false, " ", "Ana", Motivo, T0);

            acao.Should().Throw<ArgumentException>();
        }

        [Fact, DisplayName("Os campos da exclusão são gravados uma vez: não há como regravá-los")]
        public void GravadosUmaVez()
        {
            typeof(FatiaExcluidaEntity).GetProperties()
                .Where(p => p.Name is "ExcluidaEm" or "ExcluidaPorSub" or "ExcluidaPorNome" or "MotivoExclusao" or "SemFlag" or "CodigoFatia" or "AplicacaoId")
                .Should().OnlyContain(p => p.SetMethod == null || !p.SetMethod.IsPublic);
        }

        [Fact, DisplayName("RegistrarIssueDeLimpeza grava o número uma vez; repetir o mesmo número é idempotente, outro número é recusado")]
        public void RegistrarIssue()
        {
            var f = FatiaExcluidaEntity.Excluir(7, "B2", true, "sub-1", "Ana", Motivo, T0).Value;

            f.RegistrarIssueDeLimpeza(42).IsSuccess.Should().BeTrue();
            f.RegistrarIssueDeLimpeza(42).IsSuccess.Should().BeTrue();
            f.RegistrarIssueDeLimpeza(43).IsSuccess.Should().BeFalse();
            f.IssueDeLimpezaNumero.Should().Be(42);
        }

        [Theory, DisplayName("BloqueiaAbertura: só Fatia sem flag cuja linha -L ainda não está feita")]
        [InlineData(true, false, true)]
        [InlineData(true, true, false)]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        public void BloqueiaAbertura(bool semFlag, bool limpezaFeita, bool esperado)
        {
            var f = FatiaExcluidaEntity.Excluir(7, "B2", semFlag, "sub-1", "Ana", Motivo, T0).Value;

            f.BloqueiaAbertura(limpezaFeita).Should().Be(esperado);
        }
    }
}
