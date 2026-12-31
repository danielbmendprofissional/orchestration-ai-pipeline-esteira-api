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
    // E7.6 (critérios 22 e 24): a leitura da Entrega devolve, com Features:E7, o estado com a Liberação, `vezDe`, por Fatia `liberacao`, por Fluxo
    // `flagsDeProducao` (com `divergente`) e em `permissoes` podeLiberar/podeDesligar/podeReaplicar (mesmas regras das rotas). Desligada: como na E5.
    [Trait("Fatia", "E7")]
    public class ObterEntregaLiberacaoE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10, FluxoId = 30, EntregaId = 20, PessoaQueAbriu = 3, Leitor = 4;

        private sealed class OpcoesFalsas(bool e7) : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada => true;
            public bool E4Ligada => true;
            public bool E7Ligada { get; } = e7;
        }

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUrlDoGitLab _gitlab = Substitute.For<IUrlDoGitLab>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ObterEntregaLiberacaoE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), PessoaQueAbriu);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B9", false)])], T0).Value, EntregaId);
            _fluxo = Id(_entrega.Fluxos[0], FluxoId);
            foreach (var e in _fluxo.Etapas) Id(e, 300 + (long)e.Etapa);
            _gitlab.Base.Returns("https://gitlab.exemplo.com/");
            _usuario.Id.Returns("sub-leitor");
            _pessoas.ObterPorSubAsync("sub-leitor", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-leitor", "Leitor", "l@x.com", T0), Leitor));
            Acesso(false, PapelAplicacao.AprovadorNegocio);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Acesso(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private void LeitorAbriu()
            => _pessoas.ObterPorSubAsync("sub-leitor", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-leitor", "Leitor", "l@x.com", T0), PessoaQueAbriu));

        private void ConcluirProducao()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            _fluxo.AplicarAprovacao(T0);
            var quem = Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 99);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(quem, PessoaQueAbriu, true, null, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(500, T0.AddMinutes(2));
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(3));
        }

        private static LiberacaoDaFatiaEntity Liberacao(string codigo, bool semFlag, EstadoLiberacao estado, bool autoaprovacao = false)
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, codigo, semFlag, T0);
            if (estado == EstadoLiberacao.Aguardando || semFlag) return l;
            l.Decidir("sub-n", "Negocio", T0.AddMinutes(10), autoaprovacao, autoaprovacao ? "motivo da autoaprovacao" : null).IsSuccess.Should().BeTrue();
            if (estado == EstadoLiberacao.Liberada) l.MarcarLiberada(T0.AddMinutes(11));
            if (estado == EstadoLiberacao.FalhaAoLiberar) l.MarcarFalhaAoLiberar();
            return l;
        }

        private static FlagDoAmbienteEntity Flag(bool ligado, EstadoDoFlag estado)
        {
            var f = FlagDoAmbienteEntity.Criar(ProjetoId, "B2", ligado, "sub-n", T0.AddMinutes(10));
            if (estado == EstadoDoFlag.Aplicado) f.MarcarAplicado(T0.AddMinutes(11));
            if (estado == EstadoDoFlag.Falhou) f.MarcarFalhou(T0.AddMinutes(11));
            return f;
        }

        private async Task<EntregaDto> Ler(bool e7, LiberacaoDaLeitura? liberacao, IReadOnlyList<AcaoBotEntity>? acoes = null)
        {
            _query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(ProjetoId, Guid.NewGuid(), "api", "g/api")],
                Liberacao: liberacao, Orquestracao: acoes is null ? null : new OrquestracaoDaLeitura([], [], [], new Dictionary<long, Guid>(), Liberacoes: acoes)));
            var opcoes = new OpcoesFalsas(e7);
            var handler = new ObterEntregaHandler(_query, _autorizacao, _gitlab, _pessoas, _usuario, opcoes, opcoes);

            var r = await handler.Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value;
        }

        private static LiberacaoDaLeitura Dados(LiberacaoDaFatiaEntity[] fatias, FlagDoAmbienteEntity[] flags, params (long ProjetoId, string Codigo)[] divergentes)
            => new(fatias, flags, divergentes);

        [Fact, DisplayName("24: Entrega publicada e não decidida: estado publicada-aguardando-liberacao e vezDe aprovador-de-negocio")]
        public async Task PublicadaAguardandoLiberacao()
        {
            ConcluirProducao();

            var e = await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.Aguardando)], []));

            (e.Estado, e.VezDe).Should().Be(("publicada-aguardando-liberacao", "aprovador-de-negocio"));
        }

        [Fact, DisplayName("24: decidida com a Fatia selecionada liberando: em-andamento; falha-ao-liberar: bloqueada-ou-falha; liberada: concluida")]
        public async Task EstadoDepoisDaDecisao()
        {
            ConcluirProducao();
            _entrega.RegistrarDecisaoDeLiberacao("sub-n", T0.AddMinutes(10)).IsSuccess.Should().BeTrue();

            var liberando = await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.Liberando)], [Flag(true, EstadoDoFlag.Aplicando)]));
            var falha = await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.FalhaAoLiberar)], [Flag(true, EstadoDoFlag.Falhou)]));
            var liberada = await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.Liberada)], [Flag(true, EstadoDoFlag.Aplicado)]));

            (liberando.Estado, falha.Estado, liberada.Estado).Should().Be(("em-andamento", "bloqueada-ou-falha", "concluida"));
        }

        [Fact, DisplayName("22: Features:E7 desligada: estado e vezDe como na E5 e nenhum campo novo na leitura")]
        public async Task Desligada()
        {
            ConcluirProducao();
            var dados = Dados([Liberacao("B2", false, EstadoLiberacao.Liberada, autoaprovacao: true)], [Flag(true, EstadoDoFlag.Aplicado)], (ProjetoId, "B2"));

            var e = await Ler(false, dados);

            (e.Estado, e.VezDe).Should().Be(("em-andamento", null));
            var f = e.Fluxos.Single();
            f.FlagsDeProducao.Should().BeNull();
            f.Fatias.Should().OnlyContain(x => x.Liberacao == null);
            (f.Permissoes.PodeLiberar, f.Permissoes.PodeDesligar, f.Permissoes.PodeReaplicar).Should().Be(((bool?)null, (bool?)null, (bool?)null));
        }

        [Fact, DisplayName("24: Fatia com liberacao{estado, semFlag, decididaPor, autoaprovacao}; sem linha de Liberação o campo fica nulo")]
        public async Task LiberacaoDaFatia()
        {
            ConcluirProducao();

            var f = (await Ler(true, Dados(
                [Liberacao("B2", false, EstadoLiberacao.Liberada, autoaprovacao: true), Liberacao("B9", true, EstadoLiberacao.Liberada)], [Flag(true, EstadoDoFlag.Aplicado)]))).Fluxos.Single();

            var b2 = f.Fatias.Single(x => x.Codigo == "B2").Liberacao!;
            (b2.Estado, b2.SemFlag, b2.DecididaPor, b2.Autoaprovacao).Should().Be(("liberada", false, "Negocio", true));
            var b9 = f.Fatias.Single(x => x.Codigo == "B9").Liberacao!;
            (b9.Estado, b9.SemFlag, b9.DecididaPor, b9.Autoaprovacao).Should().Be(("liberada", true, null, false));

            var sem = (await Ler(true, Dados([], []))).Fluxos.Single();
            sem.Fatias.Should().OnlyContain(x => x.Liberacao == null);
        }

        [Fact, DisplayName("24: flagsDeProducao do Fluxo: Fatia, ligado, estado e divergente (DivergenciaDeFlag aberta)")]
        public async Task FlagsDeProducao()
        {
            ConcluirProducao();
            var dados = Dados([Liberacao("B2", false, EstadoLiberacao.Liberada)], [Flag(true, EstadoDoFlag.Aplicado)], (ProjetoId, "B2"));

            var comDivergencia = (await Ler(true, dados)).Fluxos.Single().FlagsDeProducao!;
            var semDivergencia = (await Ler(true, Dados(dados.Fatias.ToArray(), dados.Flags.ToArray()))).Fluxos.Single().FlagsDeProducao!;
            var semFlags = (await Ler(true, Dados([], []))).Fluxos.Single().FlagsDeProducao!;

            var b2 = comDivergencia.Should().ContainSingle().Subject;
            (b2.Fatia, b2.Ligado, b2.Estado, b2.Divergente).Should().Be(("B2", true, "aplicado", true));
            semDivergencia.Single().Divergente.Should().BeFalse();
            semFlags.Should().BeEmpty();
        }

        private static AcaoBotEntity AcaoDeFlag(long id, TipoAcaoBot tipo, DateTime pedidaEm, long? pipeline)
        {
            var a = Id(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, tipo, AmbienteDeploy.Producao, 1, Leitor, pedidaEm, "B2").Value, id);
            typeof(AcaoBotEntity).GetProperty(nameof(AcaoBotEntity.PipelineId))!.SetValue(a, pipeline);
            return a;
        }

        [Fact, DisplayName("Desligar na espera do dependente: a Ação nova, ainda sem pipeline, não mostra a pipeline que ligou o flag")]
        public async Task PipelineDaAcaoMaisNova()
        {
            ConcluirProducao();
            var liberar = AcaoDeFlag(1, TipoAcaoBot.Liberar, T0.AddMinutes(10), 900);
            var desligar = AcaoDeFlag(2, TipoAcaoBot.AplicarFlags, T0.AddMinutes(20), null);
            var dados = Dados([Liberacao("B2", false, EstadoLiberacao.Liberada)], [Flag(false, EstadoDoFlag.Aplicando)]);

            var soLigou = (await Ler(true, dados, [liberar])).Fluxos.Single().FlagsDeProducao!.Single();
            var desligando = (await Ler(true, dados, [liberar, desligar])).Fluxos.Single().FlagsDeProducao!.Single();

            soLigou.PipelineUrl.Should().EndWith("/900");
            desligando.PipelineUrl.Should().BeNull();
        }

        [Fact, DisplayName("24: podeLiberar: Aprovador de negócio com a Entrega publicada e não decidida; quem abriu não (MOR sim); Publicador e Entrega decidida não")]
        public async Task PodeLiberar()
        {
            ConcluirProducao();
            var dados = Dados([Liberacao("B2", false, EstadoLiberacao.Aguardando)], []);

            var negocio = (await Ler(true, dados)).Fluxos.Single().Permissoes.PodeLiberar;
            Acesso(false, PapelAplicacao.Publicador);
            var publicador = (await Ler(true, dados)).Fluxos.Single().Permissoes.PodeLiberar;
            Acesso(false, PapelAplicacao.AprovadorNegocio);
            LeitorAbriu();
            var abriu = (await Ler(true, dados)).Fluxos.Single().Permissoes.PodeLiberar;
            Acesso(true);
            var morQueAbriu = (await Ler(true, dados)).Fluxos.Single().Permissoes.PodeLiberar;
            _entrega.RegistrarDecisaoDeLiberacao("sub-n", T0.AddMinutes(10)).IsSuccess.Should().BeTrue();
            var decidida = (await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.Liberando)], [Flag(true, EstadoDoFlag.Aplicando)]))).Fluxos.Single().Permissoes.PodeLiberar;

            (negocio, publicador, abriu, morQueAbriu, decidida).Should().Be((true, false, false, true, false));
        }

        [Fact, DisplayName("24: podeDesligar e podeReaplicar: Fatia liberada com flag aplicado; Publicador também; Membro não; flag aplicando bloqueia os dois")]
        public async Task PodeDesligarEReaplicar()
        {
            ConcluirProducao();
            _entrega.RegistrarDecisaoDeLiberacao("sub-n", T0.AddMinutes(10)).IsSuccess.Should().BeTrue();
            var liberada = Dados([Liberacao("B2", false, EstadoLiberacao.Liberada)], [Flag(true, EstadoDoFlag.Aplicado)]);

            var negocio = (await Ler(true, liberada)).Fluxos.Single().Permissoes;
            Acesso(false, PapelAplicacao.Publicador);
            var publicador = (await Ler(true, liberada)).Fluxos.Single().Permissoes;
            Acesso(false, PapelAplicacao.Membro);
            var membro = (await Ler(true, liberada)).Fluxos.Single().Permissoes;
            Acesso(false, PapelAplicacao.AprovadorNegocio);
            var aplicando = (await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.Liberada)], [Flag(true, EstadoDoFlag.Aplicando)]))).Fluxos.Single().Permissoes;

            (negocio.PodeDesligar, negocio.PodeReaplicar).Should().Be((true, true));
            (publicador.PodeDesligar, publicador.PodeReaplicar).Should().Be((true, true));
            (membro.PodeDesligar, membro.PodeReaplicar).Should().Be((false, false));
            (aplicando.PodeDesligar, aplicando.PodeReaplicar).Should().Be((false, false));
        }

        [Fact, DisplayName("24: Fatia em falha-ao-liberar: podeDesligar e podeReaplicar (reexecuta); Fatia ainda aguardando, sem flag no banco: nenhum dos dois")]
        public async Task FalhaEAguardando()
        {
            ConcluirProducao();
            _entrega.RegistrarDecisaoDeLiberacao("sub-n", T0.AddMinutes(10)).IsSuccess.Should().BeTrue();

            var falha = (await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.FalhaAoLiberar)], [Flag(true, EstadoDoFlag.Falhou)]))).Fluxos.Single().Permissoes;
            var aguardando = (await Ler(true, Dados([Liberacao("B2", false, EstadoLiberacao.Aguardando)], []))).Fluxos.Single().Permissoes;

            (falha.PodeDesligar, falha.PodeReaplicar).Should().Be((true, true));
            (aguardando.PodeDesligar, aguardando.PodeReaplicar).Should().Be((false, false));
        }
    }
}
