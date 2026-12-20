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
    // E4.5 (critério 21): a leitura da Entrega devolve estado do Fluxo (em-fila, superado), posição na fila, ocupadoPor, superadoPor,
    // Deploys por Destino, tentativas e as permissões podeSubstituir/podeReexecutar, pelas mesmas regras das rotas.
    [Trait("Fatia", "E4")]
    public class ObterEntregaOrquestracaoE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10, PessoaLeitor = 4;

        private sealed class OpcoesFalsas(bool e3, bool e4) : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada { get; } = e3;
            public bool E4Ligada { get; } = e4;
        }

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUrlDoGitLab _gitlab = Substitute.For<IUrlDoGitLab>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly Guid _ocupante = Guid.NewGuid();
        private readonly Guid _outroNaFila = Guid.NewGuid();
        private readonly Guid _superador = Guid.NewGuid();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ObterEntregaOrquestracaoE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            foreach (var e in _fluxo.Etapas) Id(e, 300 + (long)e.Etapa);

            _gitlab.Base.Returns("https://gitlab.exemplo.com/");
            _usuario.Id.Returns("sub-leitor");
            _pessoas.ObterPorSubAsync("sub-leitor", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-leitor", "Leitor", "l@x.com", T0), PessoaLeitor));
            Acesso(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Acesso(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private OrquestracaoDaLeitura Orquestracao(IReadOnlyList<DeployDaLeitura>? deploys = null) => new(
            [new FilaDaLeitura(ProjetoId, AmbienteDeploy.Hml, 31, 1), new FilaDaLeitura(ProjetoId, AmbienteDeploy.Hml, _fluxo.Id, 2)],
            [new OcupacaoDaLeitura(ProjetoId, AmbienteDeploy.Hml, 40)],
            deploys ?? [],
            new Dictionary<long, Guid> { [40] = _ocupante, [31] = _outroNaFila, [50] = _superador });

        private async Task<FluxoDaEntregaDto> Ler(OrquestracaoDaLeitura? orquestracao, bool e4 = true)
        {
            _query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(ProjetoId, Guid.NewGuid(), "api", "g/api")], orquestracao));
            var opcoes = new OpcoesFalsas(e3: true, e4: e4);
            var handler = new ObterEntregaHandler(_query, _autorizacao, _gitlab, _pessoas, _usuario, opcoes, opcoes);

            var r = await handler.Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value.Fluxos.Single();
        }

        private void Falhou(EtapaDoFluxo etapa)
        {
            var e = _fluxo.Etapa(etapa);
            e.IniciarExecucao(1, T0.AddMinutes(1));
            e.AplicarStatusDaPipeline("failed", T0.AddMinutes(2));
        }

        [Fact, DisplayName("21: Fluxo na fila do hml: estado em-fila, posição, quem ocupa e podeSubstituir para o Publicador")]
        public async Task EmFila()
        {
            var f = await Ler(Orquestracao());

            f.Estado.Should().Be("em-fila");
            f.PosicaoNaFila.Should().Be(2);
            f.OcupadoPor.Should().Be(_ocupante);
            f.SuperadoPor.Should().BeNull();
            f.Permissoes.PodeSubstituir.Should().BeTrue();
        }

        [Fact, DisplayName("21: podeSubstituir segue a rota: MOR sim, Aprovador técnico não, e só com o Fluxo na fila")]
        public async Task PodeSubstituirSegueARota()
        {
            Acesso(true);
            (await Ler(Orquestracao())).Permissoes.PodeSubstituir.Should().BeTrue();

            Acesso(false, PapelAplicacao.AprovadorTecnico);
            (await Ler(Orquestracao())).Permissoes.PodeSubstituir.Should().BeFalse();

            Acesso(false, PapelAplicacao.Publicador);
            var foraDaFila = new OrquestracaoDaLeitura([], [new OcupacaoDaLeitura(ProjetoId, AmbienteDeploy.Hml, 40)], [], new Dictionary<long, Guid> { [40] = _ocupante });
            var f = await Ler(foraDaFila);
            f.Permissoes.PodeSubstituir.Should().BeFalse();
            f.PosicaoNaFila.Should().BeNull();
            f.OcupadoPor.Should().BeNull();
            f.Estado.Should().Be("em-andamento");
        }

        [Fact, DisplayName("21: Fluxo Superado: estado superado, superadoPor com o PublicId do Fluxo novo, sem Substituir nem Reexecutar")]
        public async Task Superado()
        {
            Falhou(EtapaDoFluxo.Qa);
            _fluxo.Superar(50, T0.AddMinutes(9));

            var f = await Ler(Orquestracao());

            f.Estado.Should().Be("superado");
            f.SuperadoPor.Should().Be(_superador);
            f.PosicaoNaFila.Should().BeNull();
            f.Permissoes.PodeSubstituir.Should().BeFalse();
            f.Permissoes.PodeReexecutar.Should().BeFalse();
            f.Etapas.Should().OnlyContain(e => !e.PodeReexecutar);
        }

        [Fact, DisplayName("21: Etapa falhou: podeReexecutar por Etapa e no Fluxo segue o papel (qa: Aprovador técnico; prd: Publicador)")]
        public async Task PodeReexecutar()
        {
            Falhou(EtapaDoFluxo.Qa);
            Acesso(false, PapelAplicacao.AprovadorTecnico);
            var tecnico = await Ler(Orquestracao());
            tecnico.Etapas.Single(e => e.Etapa == "qa").PodeReexecutar.Should().BeTrue();
            tecnico.Permissoes.PodeReexecutar.Should().BeTrue();

            Acesso(false, PapelAplicacao.Publicador);
            var publicador = await Ler(Orquestracao());
            publicador.Etapas.Single(e => e.Etapa == "qa").PodeReexecutar.Should().BeFalse();
            publicador.Permissoes.PodeReexecutar.Should().BeFalse();

            Acesso(true);
            (await Ler(Orquestracao())).Etapas.Single(e => e.Etapa == "qa").PodeReexecutar.Should().BeTrue();
        }

        [Fact, DisplayName("21: só a Etapa falhou pode ser reexecutada; Etapa em outro estado não")]
        public async Task SoFalhou()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, T0.AddMinutes(1));
            Acesso(true);

            var f = await Ler(Orquestracao());

            f.Etapas.Should().OnlyContain(e => !e.PodeReexecutar);
            f.Permissoes.PodeReexecutar.Should().BeFalse();
        }

        [Fact, DisplayName("21: por Etapa vêm as tentativas de disparo e os Deploys por Destino em ordem, com o estado em kebab-case")]
        public async Task DeploysETentativas()
        {
            Falhou(EtapaDoFluxo.Hml);
            _fluxo.Etapa(EtapaDoFluxo.Hml).Reexecutar(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            var hmlId = _fluxo.Etapa(EtapaDoFluxo.Hml).Id;
            var deploys = new List<DeployDaLeitura>
            {
                new(hmlId, "cluster-b", 1, EstadoDeploy.Falhou),
                new(hmlId, "cluster-a", 0, EstadoDeploy.Concluido),
                new(_fluxo.Etapa(EtapaDoFluxo.Qa).Id, "cluster-qa", 0, EstadoDeploy.Executando),
            };

            var f = await Ler(Orquestracao(deploys));

            var hml = f.Etapas.Single(e => e.Etapa == "hml");
            hml.Tentativas.Should().Be(1);
            hml.Deploys.Select(d => (d.Destino, d.Estado)).Should().Equal(("cluster-a", "concluido"), ("cluster-b", "falhou"));
            f.Etapas.Single(e => e.Etapa == "qa").Deploys.Should().ContainSingle().Which.Should().Be(new DeployDto("cluster-qa", "executando"));
            f.Etapas.Single(e => e.Etapa == "prd").Deploys.Should().BeEmpty();
        }

        [Fact, DisplayName("20: Features:E4 desligada: leitura como a da E3 (sem fila, ocupação, deploys nem botões novos)")]
        public async Task FlagDesligada()
        {
            Falhou(EtapaDoFluxo.Qa);
            Acesso(true);
            var deploys = new List<DeployDaLeitura> { new(_fluxo.Etapa(EtapaDoFluxo.Qa).Id, "cluster-qa", 0, EstadoDeploy.Falhou) };

            var f = await Ler(Orquestracao(deploys), e4: false);

            f.Estado.Should().Be("bloqueada-ou-falha");
            f.PosicaoNaFila.Should().BeNull();
            f.OcupadoPor.Should().BeNull();
            f.SuperadoPor.Should().BeNull();
            f.Permissoes.PodeSubstituir.Should().BeFalse();
            f.Permissoes.PodeReexecutar.Should().BeFalse();
            f.Etapas.Should().OnlyContain(e => !e.PodeReexecutar && e.Deploys.Count == 0);
        }

        [Fact, DisplayName("21: Reexecutar e Substituir são operações novas: Aprovador técnico (qa/hml) e Publicador (prd, Substituir); MOR todas")]
        public void Operacoes()
        {
            new AcessoAplicacao(false, [PapelAplicacao.AprovadorTecnico]).Pode(OperacaoAplicacao.Reexecutar).Should().BeTrue();
            new AcessoAplicacao(false, [PapelAplicacao.Publicador]).Pode(OperacaoAplicacao.Reexecutar).Should().BeFalse();
            new AcessoAplicacao(false, [PapelAplicacao.Publicador]).Pode(OperacaoAplicacao.ReexecutarProducao).Should().BeTrue();
            new AcessoAplicacao(false, [PapelAplicacao.AprovadorTecnico]).Pode(OperacaoAplicacao.ReexecutarProducao).Should().BeFalse();
            new AcessoAplicacao(true, []).Pode(OperacaoAplicacao.Reexecutar).Should().BeTrue();
            new AcessoAplicacao(true, []).Pode(OperacaoAplicacao.ReexecutarProducao).Should().BeTrue();
        }

        [Fact, DisplayName("E6 review: Fluxo cancelado não está na fila: sem posição e sem Substituir, mesmo com a linha da fila ainda lida")]
        [Trait("Fatia", "E6")]
        public async Task CanceladoForaDaFila()
        {
            _fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo do cancelamento", "sub-c", "Cancelador", T0.AddMinutes(9)).IsSuccess.Should().BeTrue();

            var f = await Ler(Orquestracao());

            f.PosicaoNaFila.Should().BeNull();
            f.Permissoes.PodeSubstituir.Should().BeFalse();
        }
    }
}
