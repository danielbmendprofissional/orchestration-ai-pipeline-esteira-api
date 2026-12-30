using AwesomeAssertions;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Tests.Entregas
{
    public class EsperaDoGitLabTests
    {
        private static readonly DateTime Agora = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

        private static FluxoEntity Fluxo(DateTime qaEm)
        {
            var fluxo = (FluxoEntity)Activator.CreateInstance(typeof(FluxoEntity), nonPublic: true)!;
            var qa = (EtapaFluxoEntity)Activator.CreateInstance(typeof(EtapaFluxoEntity), nonPublic: true)!;
            typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.Etapa))!.SetValue(qa, EtapaDoFluxo.Qa);
            typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.AtualizadaEm))!.SetValue(qa, qaEm);
            var etapas = (List<EtapaFluxoEntity>)typeof(FluxoEntity)
                .GetField("_etapas", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(fluxo)!;
            etapas.Add(qa);
            return fluxo;
        }

        private static AcaoBotEntity Disparo(DateTime em) => AcaoBotEntity.CriarDeFluxo(1, 1, 0, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 1, 1, em)
            is var criada && criada.IsSuccess ? criada.Value : throw new InvalidOperationException();

        [Fact]
        public void Espera_enquanto_a_Acao_esta_na_fila_ou_o_GitLab_ainda_nao_mexeu_na_Etapa()
        {
            var acao = Disparo(Agora.AddSeconds(-5));
            EsperaDoGitLab.De(Fluxo(Agora.AddMinutes(-1)), [acao], Agora).Should().BeTrue();

            acao.Iniciar(Agora.AddSeconds(-4));
            acao.Confirmar(Agora.AddSeconds(-3));
            EsperaDoGitLab.De(Fluxo(Agora.AddMinutes(-1)), [acao], Agora).Should().BeTrue();
            EsperaDoGitLab.De(Fluxo(Agora.AddSeconds(-1)), [acao], Agora).Should().BeFalse();
        }

        [Fact]
        public void Nao_espera_sem_Acao_nem_depois_do_limite()
        {
            EsperaDoGitLab.De(Fluxo(Agora), null, Agora).Should().BeFalse();
            EsperaDoGitLab.De(Fluxo(Agora.AddHours(-1)), [Disparo(Agora - EsperaDoGitLab.Limite)], Agora).Should().BeFalse();
        }
    }
}
