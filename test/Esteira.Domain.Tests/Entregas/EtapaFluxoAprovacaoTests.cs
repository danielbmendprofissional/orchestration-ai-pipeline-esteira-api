using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E3.1 (spec 05-aprovacoes-e-atalho.md, critérios 2, 3, 6, 7, 9): Aprovar/Reprovar/Confirmar/Pular e prd movendo-se.
    [Trait("Fatia", "E3")]
    public class EtapaFluxoAprovacaoTests
    {
        private static readonly DateTime T0 = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime T1 = T0.AddMinutes(5);
        private static readonly DateTime T2 = T0.AddMinutes(10);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0);
        private static readonly PessoaEntity Decisor = PessoaEntity.Criar("sub-dec", "Decisor", "d@x.com", T0);
        private const long OutroQueAbriu = 99;
        private const string Motivo = "motivo com dez ou mais";

        private static FluxoEntity Fluxo()
        {
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p1", "p1", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            return EntregaEntity.Abrir(App, Quem, itens, T0).Value.Fluxos[0];
        }

        private static EtapaFluxoEntity Aguardando(EtapaDoFluxo qual)
        {
            var etapa = Fluxo().Etapa(qual);
            etapa.IniciarExecucao(1, T1);
            etapa.AplicarStatusDaPipeline("success", T1.AddMinutes(1));
            return etapa;
        }

        private static FluxoEntity FluxoComPrdAguardando()
        {
            var fluxo = Fluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T1);
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T1);
            fluxo.AplicarAprovacao(T1);
            return fluxo;
        }

        [Theory, DisplayName("Aprovar qa/hml aguardando-aprovacao -> concluido, grava quem e quando")]
        [InlineData(EtapaDoFluxo.Qa)]
        [InlineData(EtapaDoFluxo.Hml)]
        public void Aprova(EtapaDoFluxo qual)
        {
            var etapa = Aguardando(qual);

            var r = etapa.Aprovar(Decisor, OutroQueAbriu, false, null, T2);

            r.IsSuccess.Should().BeTrue();
            (etapa.Estado, etapa.DecididaPorSub, etapa.DecididaPorNome, etapa.DecididaEm, etapa.Autoaprovacao, etapa.MotivoDaDecisao)
                .Should().Be((EstadoEtapa.Concluido, "sub-dec", "Decisor", (DateTime?)T2, false, (string?)null));
        }

        [Fact, DisplayName("Aprovar com motivo opcional válido grava o motivo")]
        public void AprovaComMotivo()
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);
            etapa.Aprovar(Decisor, OutroQueAbriu, false, Motivo, T2).IsSuccess.Should().BeTrue();
            etapa.MotivoDaDecisao.Should().Be(Motivo);
        }

        [Theory, DisplayName("Motivo opcional que venha fora de 10-2000 -> 422 aprovacao.corpo-invalido, nada muda")]
        [InlineData("curto")]
        [InlineData("")]
        public void MotivoOpcionalInvalido(string motivo)
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);
            var r = etapa.Aprovar(Decisor, OutroQueAbriu, false, motivo, T2);
            (r.Errors[0].Code, r.Errors[0].Type, etapa.Estado).Should().Be(("aprovacao.corpo-invalido", TipoErro.Validation, EstadoEtapa.AguardandoAprovacao));
        }

        [Fact, DisplayName("Motivo acima de 2000 -> corpo-invalido; 2000 vale")]
        public void MotivoGrande()
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);
            etapa.Aprovar(Decisor, OutroQueAbriu, false, new string('x', 2001), T2).Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            etapa.Aprovar(Decisor, OutroQueAbriu, false, new string('x', 2000), T2).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("Critério 3: Reprovar qa/hml com motivo -> reprovada, registra quem e por quê")]
        [InlineData(EtapaDoFluxo.Qa)]
        [InlineData(EtapaDoFluxo.Hml)]
        public void Reprova(EtapaDoFluxo qual)
        {
            var etapa = Aguardando(qual);

            var r = etapa.Reprovar(Decisor, Motivo, T2);

            r.IsSuccess.Should().BeTrue();
            (etapa.Estado, etapa.DecididaPorSub, etapa.DecididaEm, etapa.MotivoDaDecisao, etapa.Autoaprovacao)
                .Should().Be((EstadoEtapa.Reprovada, "sub-dec", (DateTime?)T2, Motivo, false));
        }

        [Fact, DisplayName("Reprovar sem motivo ou com motivo curto -> 422 aprovacao.corpo-invalido")]
        public void ReprovaSemMotivo()
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);
            etapa.Reprovar(Decisor, null!, T2).Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            etapa.Reprovar(Decisor, "curto", T2).Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            etapa.Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Fact, DisplayName("Critério 3: quem abriu pode reprovar (sem a restrição)")]
        public void QuemAbriuReprova()
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);
            etapa.Reprovar(Quem, Motivo, T2).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("Critério 6: quem abriu, sem ser MOR, não aprova -> 403 aprovacao.quem-abriu-nao-decide")]
        public void QuemAbriuNaoAprova()
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);

            var r = etapa.Aprovar(Quem, Quem.Id, false, Motivo, T2);

            (r.Errors[0].Code, r.Errors[0].Type, etapa.Estado).Should().Be(("aprovacao.quem-abriu-nao-decide", TipoErro.Forbidden, EstadoEtapa.AguardandoAprovacao));
        }

        [Fact, DisplayName("Critério 6: quem abriu, sem ser MOR, não confirma a produção")]
        public void QuemAbriuNaoConfirma()
        {
            var prd = FluxoComPrdAguardando().Etapa(EtapaDoFluxo.Prd);
            var r = prd.Confirmar(Quem, Quem.Id, false, Motivo, T2);
            (r.Errors[0].Code, r.Errors[0].Type, prd.ConfirmadaEm).Should().Be(("aprovacao.quem-abriu-nao-decide", TipoErro.Forbidden, (DateTime?)null));
        }

        [Fact, DisplayName("Critério 7: MOR que abriu aprova com motivo -> aceita e marca Autoaprovacao")]
        public void MorAutoaprova()
        {
            var etapa = Aguardando(EtapaDoFluxo.Hml);
            etapa.Aprovar(Quem, Quem.Id, true, Motivo, T2).IsSuccess.Should().BeTrue();
            (etapa.Estado, etapa.Autoaprovacao, etapa.MotivoDaDecisao).Should().Be((EstadoEtapa.Concluido, true, Motivo));
        }

        [Theory, DisplayName("Critério 7: MOR que abriu sem motivo (ou motivo curto) -> 422 aprovacao.corpo-invalido")]
        [InlineData(null)]
        [InlineData("curto")]
        public void MorAutoaprovaSemMotivo(string? motivo)
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);
            var r = etapa.Aprovar(Quem, Quem.Id, true, motivo, T2);
            (r.Errors[0].Code, r.Errors[0].Type, etapa.Estado).Should().Be(("aprovacao.corpo-invalido", TipoErro.Validation, EstadoEtapa.AguardandoAprovacao));
        }

        [Fact, DisplayName("MOR que não abriu aprova sem motivo e sem Autoaprovacao")]
        public void MorNaoAbriu()
        {
            var etapa = Aguardando(EtapaDoFluxo.Qa);
            etapa.Aprovar(Decisor, OutroQueAbriu, true, null, T2).IsSuccess.Should().BeTrue();
            etapa.Autoaprovacao.Should().BeFalse();
        }

        [Fact, DisplayName("Critério 7: MOR que abriu confirma a produção com motivo -> Autoaprovacao")]
        public void MorAutoconfirma()
        {
            var prd = FluxoComPrdAguardando().Etapa(EtapaDoFluxo.Prd);
            prd.Confirmar(Quem, Quem.Id, true, Motivo, T2).IsSuccess.Should().BeTrue();
            (prd.Estado, prd.ConfirmadaEm, prd.Autoaprovacao, prd.DecididaPorSub).Should().Be((EstadoEtapa.AguardandoAprovacao, (DateTime?)T2, true, "sub-abriu"));
        }

        [Fact, DisplayName("Confirmar não muda o estado; segunda confirmação -> 409 aprovacao.estado-invalido")]
        public void ConfirmaUmaVez()
        {
            var prd = FluxoComPrdAguardando().Etapa(EtapaDoFluxo.Prd);
            prd.Confirmar(Decisor, OutroQueAbriu, false, null, T2).IsSuccess.Should().BeTrue();
            prd.Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);

            var r = prd.Confirmar(Decisor, OutroQueAbriu, false, null, T2.AddMinutes(1));

            (r.Errors[0].Code, r.Errors[0].Type, prd.ConfirmadaEm).Should().Be(("aprovacao.estado-invalido", TipoErro.Conflict, (DateTime?)T2));
        }

        [Fact, DisplayName("Confirmar fora de aguardando-aprovacao (prd nao-iniciado) -> estado-invalido")]
        public void ConfirmaForaDoEstado()
        {
            Fluxo().Etapa(EtapaDoFluxo.Prd).Confirmar(Decisor, OutroQueAbriu, false, null, T2).Errors[0].Code.Should().Be("aprovacao.estado-invalido");
        }

        [Fact, DisplayName("Aprovar/Reprovar na prd -> estado-invalido; Confirmar em qa -> estado-invalido")]
        public void EtapaErrada()
        {
            var prd = FluxoComPrdAguardando().Etapa(EtapaDoFluxo.Prd);
            prd.Aprovar(Decisor, OutroQueAbriu, false, null, T2).Errors[0].Code.Should().Be("aprovacao.estado-invalido");
            prd.Reprovar(Decisor, Motivo, T2).Errors[0].Code.Should().Be("aprovacao.estado-invalido");
            Aguardando(EtapaDoFluxo.Qa).Confirmar(Decisor, OutroQueAbriu, false, null, T2).Errors[0].Code.Should().Be("aprovacao.estado-invalido");
        }

        [Theory, DisplayName("Critério 9: qa fora de aguardando-aprovacao -> 409 aprovacao.estado-invalido, sem mudar nada")]
        [InlineData(EstadoEtapa.NaoIniciado)]
        [InlineData(EstadoEtapa.Executando)]
        [InlineData(EstadoEtapa.Bloqueada)]
        [InlineData(EstadoEtapa.Concluido)]
        [InlineData(EstadoEtapa.Reprovada)]
        [InlineData(EstadoEtapa.Pulada)]
        [InlineData(EstadoEtapa.Falhou)]
        public void ForaDaTabela(EstadoEtapa origem)
        {
            var etapa = Em(origem);
            var antes = (etapa.DecididaPorSub, etapa.AtualizadaEm);

            var a = etapa.Aprovar(Decisor, OutroQueAbriu, false, null, T2.AddHours(1));
            var r = etapa.Reprovar(Decisor, Motivo, T2.AddHours(1));

            (a.Errors[0].Code, a.Errors[0].Type, r.Errors[0].Code, etapa.Estado, (etapa.DecididaPorSub, etapa.AtualizadaEm))
                .Should().Be(("aprovacao.estado-invalido", TipoErro.Conflict, "aprovacao.estado-invalido", origem, antes));
        }

        [Fact, DisplayName("Reprovada é terminal: não aprova nem pula")]
        public void ReprovadaTerminal()
        {
            var etapa = Em(EstadoEtapa.Reprovada);
            etapa.Aprovar(Decisor, OutroQueAbriu, false, null, T2).IsSuccess.Should().BeFalse();
            etapa.Pular("a", "motivo", T2).IsSuccess.Should().BeFalse();
        }

        [Theory, DisplayName("Atalho: Pular aceita nao-iniciado, executando, aguardando-aprovacao, bloqueada e falhou")]
        [InlineData(EstadoEtapa.NaoIniciado)]
        [InlineData(EstadoEtapa.Executando)]
        [InlineData(EstadoEtapa.AguardandoAprovacao)]
        [InlineData(EstadoEtapa.Bloqueada)]
        [InlineData(EstadoEtapa.Falhou)]
        public void PulaDeOrigensDoAtalho(EstadoEtapa origem)
        {
            var etapa = Em(origem);
            etapa.Pular("ana", "ordem superior", T2).IsSuccess.Should().BeTrue();
            (etapa.Estado, etapa.PuladaPor, etapa.PuladaMotivo).Should().Be((EstadoEtapa.Pulada, "ana", "ordem superior"));
        }

        [Theory, DisplayName("Atalho: Pular não aceita concluido, pulada nem reprovada")]
        [InlineData(EstadoEtapa.Concluido)]
        [InlineData(EstadoEtapa.Pulada)]
        [InlineData(EstadoEtapa.Reprovada)]
        public void PularRecusa(EstadoEtapa origem)
        {
            var etapa = Em(origem);
            etapa.Pular("ana", "x", T2).IsSuccess.Should().BeFalse();
            etapa.Estado.Should().Be(origem);
        }

        [Fact, DisplayName("Critério 2: qa e hml concluido/pulada -> AplicarAprovacao leva a prd a aguardando-aprovacao")]
        public void PrdSeMove()
        {
            var fluxo = Fluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T1);
            fluxo.AplicarAprovacao(T1);
            fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.NaoIniciado);

            var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
            hml.IniciarExecucao(1, T1);
            hml.AplicarStatusDaPipeline("success", T1.AddMinutes(1));
            hml.Aprovar(Decisor, OutroQueAbriu, false, null, T2);
            fluxo.AplicarAprovacao(T2);

            fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Fact, DisplayName("AplicarAprovacao não mexe na prd fora de nao-iniciado (idempotente)")]
        public void PrdIdempotente()
        {
            var fluxo = FluxoComPrdAguardando();
            fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(Decisor, OutroQueAbriu, false, null, T2);
            fluxo.AplicarAprovacao(T2.AddMinutes(1));
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            (prd.Estado, prd.ConfirmadaEm).Should().Be((EstadoEtapa.AguardandoAprovacao, (DateTime?)T2));
        }

        private static EtapaFluxoEntity Em(EstadoEtapa estado)
        {
            var etapa = Fluxo().Etapa(EtapaDoFluxo.Qa);
            switch (estado)
            {
                case EstadoEtapa.Executando: etapa.IniciarExecucao(1, T1); break;
                case EstadoEtapa.AguardandoAprovacao: etapa.IniciarExecucao(1, T1); etapa.AplicarStatusDaPipeline("success", T1.AddMinutes(1)); break;
                case EstadoEtapa.Falhou: etapa.IniciarExecucao(1, T1); etapa.AplicarStatusDaPipeline("failed", T1.AddMinutes(1)); break;
                case EstadoEtapa.Bloqueada: etapa.IniciarExecucao(1, T1); etapa.Bloquear("gate.bloqueado", T1.AddMinutes(1)); break;
                case EstadoEtapa.Concluido: etapa.IniciarExecucao(1, T1); etapa.AplicarStatusDaPipeline("success", T1.AddMinutes(1)); etapa.Aprovar(Decisor, OutroQueAbriu, false, null, T1.AddMinutes(2)); break;
                case EstadoEtapa.Reprovada: etapa.IniciarExecucao(1, T1); etapa.AplicarStatusDaPipeline("success", T1.AddMinutes(1)); etapa.Reprovar(Decisor, Motivo, T1.AddMinutes(2)); break;
                case EstadoEtapa.Pulada: etapa.Pular("p", "m", T1); break;
            }
            etapa.Estado.Should().Be(estado);
            return etapa;
        }
    }
}
