using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7.1 (critério 1, parte de domínio): a Liberação da Fatia nasce aguardando (com flag) ou liberada (sem flag).
    [Trait("Fatia", "E7")]
    public class LiberacaoDaFatiaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        [Fact, DisplayName("1: Fatia com flag nasce aguardando, sem decisão nem LiberadaEm")]
        public void ComFlagNasceAguardando()
        {
            var l = LiberacaoDaFatiaEntity.Criar(7, 30, "b2", semFlag: false, T0);

            (l.AplicacaoId, l.EntregaId, l.CodigoFatia, l.Estado, l.SemFlag).Should().Be((7L, 30L, "B2", EstadoLiberacao.Aguardando, false));
            (l.DecididaEm, l.DecididaPorSub, l.LiberadaEm, l.Autoaprovacao).Should().Be((null, null, null, false));
        }

        [Fact, DisplayName("1: Fatia sem flag nasce liberada, com SemFlag e LiberadaEm")]
        public void SemFlagNasceLiberada()
        {
            var l = LiberacaoDaFatiaEntity.Criar(7, 30, "B3", semFlag: true, T0);

            (l.Estado, l.SemFlag, l.LiberadaEm).Should().Be((EstadoLiberacao.Liberada, true, T0));
        }
    }

    [Trait("Fatia", "E7")]
    public class FlagDoAmbienteE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        private static FlagDoAmbienteEntity Aplicado(bool ligado = true)
        {
            var f = FlagDoAmbienteEntity.Criar(10, "b2", ligado, "sub-1", T0);
            f.MarcarAplicado(T0).IsSuccess.Should().BeTrue();
            return f;
        }

        [Fact, DisplayName("Criar: produção, código em maiúsculo, Estado aplicando")]
        public void Criar()
        {
            var f = FlagDoAmbienteEntity.Criar(10, "b2", true, "sub-1", T0);

            (f.ProjetoId, f.Ambiente, f.CodigoFatia, f.Ligado, f.Estado, f.AtualizadoEm, f.AtualizadoPorSub)
                .Should().Be((10L, Esteira.Domain.Aplicacoes.AmbienteDeploy.Producao, "B2", true, EstadoDoFlag.Aplicando, T0, "sub-1"));
        }

        [Fact, DisplayName("aplicando -> aplicado e aplicando -> falhou; repetir o mesmo destino é idempotente")]
        public void TransicoesDePipeline()
        {
            var a = FlagDoAmbienteEntity.Criar(10, "B2", true, "s", T0);
            a.MarcarAplicado(T0).IsSuccess.Should().BeTrue();
            a.MarcarAplicado(T0).IsSuccess.Should().BeTrue();
            a.Estado.Should().Be(EstadoDoFlag.Aplicado);

            var b = FlagDoAmbienteEntity.Criar(10, "B3", true, "s", T0);
            b.MarcarFalhou(T0).IsSuccess.Should().BeTrue();
            b.MarcarFalhou(T0).IsSuccess.Should().BeTrue();
            b.Estado.Should().Be(EstadoDoFlag.Falhou);
        }

        [Fact, DisplayName("aplicado não vira falhou e falhou não vira aplicado por evento solto")]
        public void TransicaoForaDaTabela()
        {
            var a = Aplicado();
            var r = a.MarcarFalhou(T0);
            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("flag.transicao-invalida");
            a.Estado.Should().Be(EstadoDoFlag.Aplicado);
        }

        [Fact, DisplayName("Desligar e Reaplicar recusam com flag.em-aplicacao enquanto aplicando")]
        public void EmAplicacaoRecusa()
        {
            var f = FlagDoAmbienteEntity.Criar(10, "B2", true, "s", T0);

            f.Desligar("s2", T0).Errors.Single().Code.Should().Be("flag.em-aplicacao");
            f.Reaplicar("s2", T0).Errors.Single().Code.Should().Be("flag.em-aplicacao");
            f.Ligar("s2", T0).Errors.Single().Code.Should().Be("flag.em-aplicacao");
            f.Ligado.Should().BeTrue();
        }

        [Fact, DisplayName("Desligar: Ligado=false, aplicando; Ligar: Ligado=true, aplicando; Reaplicar mantém o valor e volta a aplicando")]
        public void ComandosGravamIntencao()
        {
            var f = Aplicado();
            f.Desligar("s2", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            (f.Ligado, f.Estado, f.AtualizadoPorSub, f.AtualizadoEm).Should().Be((false, EstadoDoFlag.Aplicando, "s2", T0.AddMinutes(1)));

            f.MarcarAplicado(T0).IsSuccess.Should().BeTrue();
            f.Ligar("s3", T0).IsSuccess.Should().BeTrue();
            (f.Ligado, f.Estado).Should().Be((true, EstadoDoFlag.Aplicando));

            f.MarcarFalhou(T0);
            f.Reaplicar("s4", T0).IsSuccess.Should().BeTrue();
            (f.Ligado, f.Estado, f.AtualizadoPorSub).Should().Be((true, EstadoDoFlag.Aplicando, "s4"));
        }
    }

    [Trait("Fatia", "E7")]
    public class DivergenciaDeFlagE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        [Fact, DisplayName("Criar abre a divergência; Resolver grava ResolvidaEm uma vez")]
        public void CriarEResolver()
        {
            var d = DivergenciaDeFlagEntity.Criar(10, "b2", ValorDoFlag.Ligado, ValorDoFlag.Ausente, T0);

            (d.ProjetoId, d.CodigoFatia, d.Esperado, d.Real, d.DetectadaEm, d.ResolvidaEm)
                .Should().Be((10L, "B2", ValorDoFlag.Ligado, ValorDoFlag.Ausente, T0, null));

            d.Resolver(T0.AddMinutes(5));
            d.Resolver(T0.AddMinutes(9));
            d.ResolvidaEm.Should().Be(T0.AddMinutes(5));
        }
    }
}
