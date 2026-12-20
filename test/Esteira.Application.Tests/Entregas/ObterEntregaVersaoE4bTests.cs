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
using Esteira.Domain.Fatias;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4b.6 (critérios 7, 13, 15): a leitura da Entrega devolve versao{numero, prevista, previstaProvisoria, rotulo{estado, aplicadoEm}} e
    // permissoes.podeAlterarTipo / podeReaplicarRotulo (mesmo predicado das rotas). Com Features:E4b desligada nada disso aparece.
    [Trait("Fatia", "E4b")]
    public class ObterEntregaVersaoE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10, FluxoId = 30;

        private sealed class OpcoesFalsas(bool e4, bool e4b) : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada => true;
            public bool E4Ligada { get; } = e4;
            public bool E4bLigada { get; } = e4b;
        }

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUrlDoGitLab _gitlab = Substitute.For<IUrlDoGitLab>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ObterEntregaVersaoE4bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoId);
            foreach (var e in _fluxo.Etapas) Id(e, 300 + (long)e.Etapa);
            _gitlab.Base.Returns("https://gitlab.exemplo.com/");
            _usuario.Id.Returns("sub-leitor");
            _pessoas.ObterPorSubAsync("sub-leitor", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-leitor", "Leitor", "l@x.com", T0), 4));
            Acesso(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Acesso(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private static OrquestracaoDaLeitura Orq(string[]? versoes = null, long? ocupanteDaProducao = null, AcaoBotEntity? ultimaAcao = null, bool projetoSemChave = false)
            => new([], ocupanteDaProducao is null ? [] : [new OcupacaoDaLeitura(ProjetoId, AmbienteDeploy.Producao, ocupanteDaProducao.Value)], [],
                new Dictionary<long, Guid>(), null,
                projetoSemChave ? new Dictionary<long, IReadOnlyList<string>>() : new Dictionary<long, IReadOnlyList<string>> { [ProjetoId] = versoes ?? [] },
                ultimaAcao is null ? new Dictionary<long, AcaoBotEntity>() : new Dictionary<long, AcaoBotEntity> { [FluxoId] = ultimaAcao });

        private async Task<FluxoDaEntregaDto> Ler(OrquestracaoDaLeitura orq, bool e4b = true, bool propriaEsteira = false, DateTime? agora = null)
        {
            _query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(ProjetoId, Guid.NewGuid(), "api", "g/api", propriaEsteira)], orq));
            var opcoes = new OpcoesFalsas(e4: true, e4b: e4b);
            var relogio = Substitute.For<TimeProvider>();
            relogio.GetUtcNow().Returns(new DateTimeOffset(agora ?? T0.AddHours(3), TimeSpan.Zero));
            var handler = new ObterEntregaHandler(_query, _autorizacao, _gitlab, _pessoas, _usuario, opcoes, opcoes, relogio);

            var r = await handler.Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value.Fluxos.Single();
        }

        private void ConcluirProducao()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            _fluxo.AplicarAprovacao(T0);
            var quem = Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 99);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(quem, 3, true, null, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(500, T0.AddMinutes(2));
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(3));
        }

        private void ComVersao() => _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();

        private static AcaoBotEntity Acao(EstadoAcaoBot estado)
        {
            var a = AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, 0, 4, T0).Value;
            if (estado == EstadoAcaoBot.Pedida) return a;
            a.Iniciar(T0.AddMinutes(5));
            if (estado == EstadoAcaoBot.Falhou) a.Falhar("acao-bot.falhou", T0.AddMinutes(6));
            return a;
        }

        [Fact, DisplayName("7: Projeto sem nenhuma versão gravada (a consulta não traz a chave do Projeto): prevista 1.0.0")]
        public async Task PrimeiraPrevistaSemChaveDoProjeto()
        {
            var f = await Ler(Orq(projetoSemChave: true));

            f.Versao!.Prevista.Should().Be("1.0.0");
        }

        [Fact, DisplayName("7: sem número, produção livre, projeto sem versões: prevista 1.0.0, definitiva, rótulo nao-aplicavel")]
        public async Task PrimeiraPrevista()
        {
            var f = await Ler(Orq());

            f.Versao.Should().NotBeNull();
            f.Versao!.Numero.Should().BeNull();
            f.Versao.Prevista.Should().Be("1.0.0");
            f.Versao.PrevistaProvisoria.Should().BeFalse();
            f.Versao.Rotulo.Estado.Should().Be("nao-aplicavel");
            f.Versao.Rotulo.AplicadoEm.Should().BeNull();
        }

        [Fact, DisplayName("7: prevista pela maior versão do Projeto (numérica) e pelo tipo: minor 1.11.0, major 2.0.0")]
        public async Task PrevistaPeloTipo()
        {
            (await Ler(Orq(["1.9.0", "1.10.0", "0.3.1"]))).Versao!.Prevista.Should().Be("1.11.0");

            Acesso(false, PapelAplicacao.Publicador);
            _fluxo.AlterarTipoDaMudanca(TipoMudanca.Major).IsSuccess.Should().BeTrue();
            (await Ler(Orq(["1.9.0", "1.10.0"]))).Versao!.Prevista.Should().Be("2.0.0");
        }

        [Fact, DisplayName("7: produção ocupada por outro Fluxo: previstaProvisoria verdadeiro")]
        public async Task Provisoria()
        {
            var f = await Ler(Orq(["1.0.0"], ocupanteDaProducao: 99));

            f.Versao!.Prevista.Should().Be("1.1.0");
            f.Versao.PrevistaProvisoria.Should().BeTrue();
        }

        [Fact, DisplayName("7: Fluxo com número: numero preenchido e prevista nula")]
        public async Task ComNumero()
        {
            ComVersao();

            var f = await Ler(Orq(["1.0.0"]));

            f.Versao!.Numero.Should().Be("1.0.0");
            f.Versao.Prevista.Should().BeNull();
            f.Versao.PrevistaProvisoria.Should().BeFalse();
        }

        [Fact, DisplayName("7: Projeto da própria Esteira: sem prevista (ADR-0025)")]
        public async Task PropriaEsteira()
        {
            var f = await Ler(Orq(), propriaEsteira: true);

            f.Versao!.Prevista.Should().BeNull();
            f.Versao.PrevistaProvisoria.Should().BeFalse();
        }

        [Fact, DisplayName("16/7: Features:E4b desligada: a leitura não traz versao nem as duas permissões novas")]
        public async Task FlagDesligada()
        {
            var f = await Ler(Orq(), e4b: false);

            f.Versao.Should().BeNull();
            f.Permissoes.PodeAlterarTipo.Should().BeNull();
            f.Permissoes.PodeReaplicarRotulo.Should().BeNull();
        }

        [Fact, DisplayName("7: podeAlterarTipo: Publicador e MOR antes de confirmar; falso para Aprovador técnico, após confirmar e com número")]
        public async Task PodeAlterarTipo()
        {
            (await Ler(Orq())).Permissoes.PodeAlterarTipo.Should().BeTrue();

            Acesso(true);
            (await Ler(Orq())).Permissoes.PodeAlterarTipo.Should().BeTrue();

            Acesso(false, PapelAplicacao.AprovadorTecnico);
            (await Ler(Orq())).Permissoes.PodeAlterarTipo.Should().BeFalse();

            Acesso(false, PapelAplicacao.Publicador);
            ConcluirProducao();
            (await Ler(Orq())).Permissoes.PodeAlterarTipo.Should().BeFalse();
        }

        [Fact, DisplayName("7: podeAlterarTipo falso com número gravado")]
        public async Task PodeAlterarTipoComNumero()
        {
            ComVersao();

            (await Ler(Orq())).Permissoes.PodeAlterarTipo.Should().BeFalse();
        }

        [Fact, DisplayName("15: estado do rótulo calculado: pendente (número, prd ainda não concluiu) e aplicando (Ação pedida/executando)")]
        public async Task PendenteEAplicando()
        {
            ComVersao();
            (await Ler(Orq())).Versao!.Rotulo.Estado.Should().Be("pendente");

            ConcluirProducao();
            (await Ler(Orq(ultimaAcao: Acao(EstadoAcaoBot.Pedida)))).Versao!.Rotulo.Estado.Should().Be("aplicando");
            (await Ler(Orq(ultimaAcao: Acao(EstadoAcaoBot.Executando)))).Versao!.Rotulo.Estado.Should().Be("aplicando");
        }

        [Fact, DisplayName("15: aplicado: aplicadoEm igual a RotuladoEm")]
        public async Task Aplicado()
        {
            ComVersao();
            ConcluirProducao();
            _fluxo.RegistrarRotuloAplicado(T0.AddMinutes(30));

            var f = await Ler(Orq(ultimaAcao: Acao(EstadoAcaoBot.Confirmada)));

            f.Versao!.Rotulo.Estado.Should().Be("aplicado");
            f.Versao.Rotulo.AplicadoEm.Should().Be(T0.AddMinutes(30));
        }

        [Fact, DisplayName("13: Ação esgotada (falhou): estado falhou; a Etapa prd segue concluída e podeReaplicarRotulo é verdadeiro para o Publicador")]
        public async Task FalhouPelaAcao()
        {
            ComVersao();
            ConcluirProducao();

            var f = await Ler(Orq(ultimaAcao: Acao(EstadoAcaoBot.Falhou)));

            f.Versao!.Rotulo.Estado.Should().Be("falhou");
            f.Etapas.Single(e => e.Etapa == "prd").Estado.Should().Be("concluido");
            f.Permissoes.PodeReaplicarRotulo.Should().BeTrue();
        }

        [Fact, DisplayName("13: webhook com falha (RotuloFalhouEm): estado falhou; podeReaplicarRotulo falso para Aprovador técnico e quando não falhou")]
        public async Task FalhouPeloWebhook()
        {
            ComVersao();
            ConcluirProducao();
            (await Ler(Orq())).Permissoes.PodeReaplicarRotulo.Should().BeFalse();

            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(20));
            (await Ler(Orq())).Versao!.Rotulo.Estado.Should().Be("falhou");
            (await Ler(Orq())).Permissoes.PodeReaplicarRotulo.Should().BeTrue();

            Acesso(false, PapelAplicacao.AprovadorTecnico);
            (await Ler(Orq())).Permissoes.PodeReaplicarRotulo.Should().BeFalse();
        }

        [Fact, DisplayName("7: podeReaplicarRotulo falso enquanto a Ação da tentativa atual está em curso; com a pipeline criada e a falha gravada, verdadeiro")]
        public async Task TravaNaLeitura()
        {
            ComVersao();
            ConcluirProducao();
            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(10));
            var nova = Acao(EstadoAcaoBot.Executando);

            (await Ler(Orq(ultimaAcao: nova), agora: T0.AddMinutes(35))).Permissoes.PodeReaplicarRotulo.Should().BeFalse();

            nova.RegistrarPipeline(901);
            nova.Confirmar(T0.AddMinutes(30));
            (await Ler(Orq(ultimaAcao: nova), agora: T0.AddMinutes(35))).Permissoes.PodeReaplicarRotulo.Should().BeTrue();
        }

        [Fact, DisplayName("E6 review: Fluxo cancelado não tem versão prevista (como o Superado)")]
        [Trait("Fatia", "E6")]
        public async Task CanceladoSemPrevista()
        {
            _fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo do cancelamento", "sub-c", "Cancelador", T0.AddMinutes(9)).IsSuccess.Should().BeTrue();

            var f = await Ler(Orq());

            f.Versao!.Prevista.Should().BeNull();
        }
    }
}
