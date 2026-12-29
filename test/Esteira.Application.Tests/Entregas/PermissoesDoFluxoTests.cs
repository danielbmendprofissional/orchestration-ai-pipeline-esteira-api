using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E3.4 (spec 05, critérios 16 e 17): permissões por Fluxo na leitura, pelas mesmas regras das rotas.
    [Trait("Fatia", "E3")]
    public class PermissoesDoFluxoTests
    {
        private static readonly DateTime T0 = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0);
        private static readonly PessoaEntity Decisor = PessoaEntity.Criar("sub-dec", "Decisor", "d@x.com", T0);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static AcessoAplicacao Papel(PapelAplicacao p) => new(false, [p]);
        private static readonly AcessoAplicacao Mor = new(true, []);

        private static FluxoEntity Fluxo(EstadoEtapa qa, EstadoEtapa hml, EstadoEtapa prd, bool confirmada = false)
        {
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p1", "p1", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            var fluxo = EntregaEntity.Abrir(App, Quem, itens, T0).Value.Fluxos[0];
            Levar(fluxo.Etapa(EtapaDoFluxo.Qa), qa);
            Levar(fluxo.Etapa(EtapaDoFluxo.Hml), hml);
            Levar(fluxo.Etapa(EtapaDoFluxo.Prd), prd);
            if (confirmada)
                fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(Decisor, 99, false, null, T0.AddHours(1));
            return fluxo;
        }

        private static void Levar(EtapaFluxoEntity e, EstadoEtapa alvo)
        {
            var t = T0.AddMinutes(1);
            switch (alvo)
            {
                case EstadoEtapa.NaoIniciado: break;
                case EstadoEtapa.AguardandoAprovacao:
                    if (e.Etapa == EtapaDoFluxo.Prd) { e.GetType().GetMethod("AguardarAprovacao", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(e, [t]); break; }
                    e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("success", t.AddMinutes(1)); break;
                case EstadoEtapa.Concluido:
                    e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("success", t.AddMinutes(1)); e.Aprovar(Decisor, 99, false, null, t.AddMinutes(2)); break;
                case EstadoEtapa.Reprovada:
                    e.IniciarExecucao(1, t); e.AplicarStatusDaPipeline("success", t.AddMinutes(1)); e.Reprovar(Decisor, "motivo com dez ou mais", t.AddMinutes(2)); break;
                case EstadoEtapa.Pulada: e.Pular("p", "motivo com dez ou mais", t); break;
                case EstadoEtapa.Executando: e.IniciarExecucao(1, t); break;
                default: throw new NotSupportedException();
            }
            e.Estado.Should().Be(alvo);
        }

        private static PermissoesDoFluxoDto Calc(FluxoEntity f, AcessoAplicacao a, bool abriu = false, bool ligada = true)
            => PermissoesDoFluxo.Calcular(f, a, abriu, ligada);

        [Fact, DisplayName("16: qa aguardando: Aprovador técnico aprova e reprova; Publicador e Membro não")]
        public void QaAguardandoPorPapel()
        {
            var f = Fluxo(EstadoEtapa.AguardandoAprovacao, EstadoEtapa.NaoIniciado, EstadoEtapa.NaoIniciado);

            var t = Calc(f, Papel(PapelAplicacao.AprovadorTecnico));
            (t.PodeAprovar, t.PodeReprovar, t.PodeConfirmarProducao, t.PodeUsarAtalho, t.SeraAutoaprovacao).Should().Be((true, true, false, false, false));

            var p = Calc(f, Papel(PapelAplicacao.Publicador));
            (p.PodeAprovar, p.PodeReprovar, p.PodeConfirmarProducao, p.PodeUsarAtalho).Should().Be((false, false, false, true));

            var m = Calc(f, Papel(PapelAplicacao.Membro));
            (m.PodeAprovar, m.PodeReprovar, m.PodeConfirmarProducao, m.PodeUsarAtalho).Should().Be((false, false, false, false));
        }

        [Fact, DisplayName("16: quem abriu não aprova (nem o Aprovador), mas reprova")]
        public void QuemAbriuNaoAprova()
        {
            var f = Fluxo(EstadoEtapa.AguardandoAprovacao, EstadoEtapa.NaoIniciado, EstadoEtapa.NaoIniciado);

            var t = Calc(f, Papel(PapelAplicacao.AprovadorTecnico), abriu: true);

            (t.PodeAprovar, t.PodeReprovar, t.SeraAutoaprovacao).Should().Be((false, true, false));
        }

        [Fact, DisplayName("Fluxo revertido não aceita decisão, mas quem abriu segue avisado da autoaprovação (liberar depois)")]
        public void RevertidoMantemOAvisoDeAutoaprovacao()
        {
            var f = Fluxo(EstadoEtapa.Concluido, EstadoEtapa.Concluido, EstadoEtapa.NaoIniciado);
            typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.RevertidoEm))!.SetValue(f, T0);

            var t = Calc(f, Mor, abriu: true);

            (t.PodeAprovar, t.PodeReprovar, t.PodeConfirmarProducao, t.PodeUsarAtalho, t.SeraAutoaprovacao).Should().Be((false, false, false, false, true));
        }

        [Fact, DisplayName("16: MOR que abriu aprova como autoaprovação; MOR que não abriu, sem autoaprovação")]
        public void MorAutoaprovacao()
        {
            var f = Fluxo(EstadoEtapa.AguardandoAprovacao, EstadoEtapa.NaoIniciado, EstadoEtapa.NaoIniciado);

            var abriu = Calc(f, Mor, abriu: true);
            (abriu.PodeAprovar, abriu.PodeReprovar, abriu.PodeUsarAtalho, abriu.SeraAutoaprovacao).Should().Be((true, true, true, true));

            var outro = Calc(f, Mor);
            (outro.PodeAprovar, outro.SeraAutoaprovacao).Should().Be((true, false));
        }

        [Theory, DisplayName("16: nenhuma Etapa qa/hml aguardando: não há o que aprovar nem reprovar")]
        [InlineData(EstadoEtapa.NaoIniciado)]
        [InlineData(EstadoEtapa.Executando)]
        [InlineData(EstadoEtapa.Concluido)]
        [InlineData(EstadoEtapa.Reprovada)]
        [InlineData(EstadoEtapa.Pulada)]
        public void SemEtapaAguardando(EstadoEtapa estado)
        {
            var f = Fluxo(estado, estado == EstadoEtapa.Reprovada ? EstadoEtapa.NaoIniciado : estado, EstadoEtapa.NaoIniciado);

            var t = Calc(f, Mor);

            (t.PodeAprovar, t.PodeReprovar).Should().Be((false, false));
        }

        [Fact, DisplayName("16: hml aguardando também habilita aprovar e reprovar")]
        public void HmlAguardando()
        {
            var f = Fluxo(EstadoEtapa.Concluido, EstadoEtapa.AguardandoAprovacao, EstadoEtapa.NaoIniciado);

            var t = Calc(f, Papel(PapelAplicacao.AprovadorTecnico));

            (t.PodeAprovar, t.PodeReprovar).Should().Be((true, true));
        }

        [Fact, DisplayName("16: prd aguardando sem confirmação: Publicador confirma; quem abriu não; MOR que abriu sim; Aprovador não")]
        public void ConfirmarProducao()
        {
            var f = Fluxo(EstadoEtapa.Concluido, EstadoEtapa.Concluido, EstadoEtapa.AguardandoAprovacao);

            Calc(f, Papel(PapelAplicacao.Publicador)).PodeConfirmarProducao.Should().BeTrue();
            Calc(f, Papel(PapelAplicacao.Publicador), abriu: true).PodeConfirmarProducao.Should().BeFalse();
            var mor = Calc(f, Mor, abriu: true);
            (mor.PodeConfirmarProducao, mor.SeraAutoaprovacao).Should().Be((true, true));
            Calc(f, Papel(PapelAplicacao.AprovadorTecnico)).PodeConfirmarProducao.Should().BeFalse();
        }

        [Fact, DisplayName("16: prd já confirmada ou fora de aguardando-aprovacao: ninguém confirma")]
        public void ConfirmarSoUmaVez()
        {
            Calc(Fluxo(EstadoEtapa.Concluido, EstadoEtapa.Concluido, EstadoEtapa.AguardandoAprovacao, confirmada: true), Mor).PodeConfirmarProducao.Should().BeFalse();
            Calc(Fluxo(EstadoEtapa.AguardandoAprovacao, EstadoEtapa.NaoIniciado, EstadoEtapa.NaoIniciado), Mor).PodeConfirmarProducao.Should().BeFalse();
        }

        [Theory, DisplayName("16: Atalho só com qa e hml ainda não concluido/reprovada")]
        [InlineData(EstadoEtapa.NaoIniciado, EstadoEtapa.NaoIniciado, true)]
        [InlineData(EstadoEtapa.Executando, EstadoEtapa.NaoIniciado, true)]
        [InlineData(EstadoEtapa.AguardandoAprovacao, EstadoEtapa.NaoIniciado, true)]
        [InlineData(EstadoEtapa.Concluido, EstadoEtapa.NaoIniciado, false)]
        [InlineData(EstadoEtapa.Concluido, EstadoEtapa.AguardandoAprovacao, false)]
        [InlineData(EstadoEtapa.Reprovada, EstadoEtapa.NaoIniciado, false)]
        public void Atalho(EstadoEtapa qa, EstadoEtapa hml, bool esperado)
        {
            var f = Fluxo(qa, hml, EstadoEtapa.NaoIniciado);

            Calc(f, Papel(PapelAplicacao.Publicador)).PodeUsarAtalho.Should().Be(esperado);
            Calc(f, Mor).PodeUsarAtalho.Should().Be(esperado);
            Calc(f, Papel(PapelAplicacao.AprovadorTecnico)).PodeUsarAtalho.Should().BeFalse();
        }

        [Fact, DisplayName("17: Features:E3 desligada: tudo false, mesmo para o MOR que abriu")]
        public void FlagDesligada()
        {
            var f = Fluxo(EstadoEtapa.AguardandoAprovacao, EstadoEtapa.NaoIniciado, EstadoEtapa.NaoIniciado);

            Calc(f, Mor, abriu: true, ligada: false).Should().Be(new PermissoesDoFluxoDto(false, false, false, false, false));
        }

        [Fact, DisplayName("16: AcessoAplicacao.Pode(UsarAtalho) é do Publicador e do MOR")]
        public void OperacaoUsarAtalho()
        {
            Papel(PapelAplicacao.Publicador).Pode(OperacaoAplicacao.UsarAtalho).Should().BeTrue();
            Mor.Pode(OperacaoAplicacao.UsarAtalho).Should().BeTrue();
            Papel(PapelAplicacao.AprovadorTecnico).Pode(OperacaoAplicacao.UsarAtalho).Should().BeFalse();
            Papel(PapelAplicacao.Membro).Pode(OperacaoAplicacao.UsarAtalho).Should().BeFalse();
        }

        // ---- Leitura: o handler monta a decisão da Etapa e as permissões; "quem abriu" vem da Pessoa da sessão.
        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static (ObterEntregaHandler, EntregaEntity) Montar(bool leitorAbriu, bool e3, AcessoAplicacao acesso)
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var leitor = leitorAbriu ? abriu : Id(PessoaEntity.Criar("sub-dec", "Decisor", "d@x.com", T0), 4);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "g/api", "api", Stack.Dotnet), 10);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            Levar(entrega.Fluxos[0].Etapa(EtapaDoFluxo.Qa), EstadoEtapa.AguardandoAprovacao);

            var query = Substitute.For<IEntregaQuery>();
            query.ObterAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(
                new EntregaParaLeitura(entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(10, Guid.NewGuid(), "api", "g/api")]));
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(acesso);
            var pessoas = Substitute.For<IPessoaRepositorio>();
            pessoas.ObterPorSubAsync(leitor.Sub, Arg.Any<CancellationToken>()).Returns(leitor);
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns(leitor.Sub);
            var opcoes = Substitute.For<IOpcoesDeAprovacao>();
            opcoes.E3Ligada.Returns(e3);
            return (new ObterEntregaHandler(query, autorizacao, Substitute.For<IUrlDoGitLab>(), pessoas, usuario, opcoes), entrega);
        }

        [Fact, DisplayName("16: leitura traz permissões do Fluxo e a Etapa sem decisão com campos nulos")]
        public async Task LeituraComPermissoes()
        {
            var (h, entrega) = Montar(leitorAbriu: false, e3: true, Papel(PapelAplicacao.AprovadorTecnico));

            var r = await h.Handle(new ObterEntregaQuery(entrega.PublicId), Ct);

            var fluxo = r.Value.Fluxos.Single();
            fluxo.Permissoes.Should().Be(new PermissoesDoFluxoDto(true, true, false, false, false));
            var qa = fluxo.Etapas.Single(e => e.Etapa == "qa");
            (qa.DecididaPor, qa.DecididaEm, qa.MotivoDaDecisao, qa.Autoaprovacao, qa.ConfirmadaEm).Should().Be(((string?)null, (DateTime?)null, (string?)null, false, (DateTime?)null));
        }

        [Fact, DisplayName("16: quem lê é quem abriu (Aprovador): não aprova, reprova")]
        public async Task LeituraQuemAbriu()
        {
            var (h, entrega) = Montar(leitorAbriu: true, e3: true, Papel(PapelAplicacao.AprovadorTecnico));

            var r = await h.Handle(new ObterEntregaQuery(entrega.PublicId), Ct);

            r.Value.Fluxos.Single().Permissoes.Should().Be(new PermissoesDoFluxoDto(false, true, false, false, false));
        }

        [Fact, DisplayName("17: flag desligada: a leitura segue 200, com permissões false")]
        public async Task LeituraFlagDesligada()
        {
            var (h, entrega) = Montar(leitorAbriu: true, e3: false, Mor);

            var r = await h.Handle(new ObterEntregaQuery(entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Fluxos.Single().Permissoes.Should().Be(new PermissoesDoFluxoDto(false, false, false, false, false));
        }
    }
}
