using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4.8 (critério 27): o Reexecutar reaproveita a imagem (processo `promocao`) quando o Fluxo já tem Artefato (Sha), e reconstrói (`fluxo`)
    // sem Artefato ou com `reconstruir: true` (Aprovador técnico ou MOR). No qa só reaproveita com Orquestracao:ReaproveitarArtefatoNoQa.
    // A escolha vai na Ação (Comentario) e na auditoria.
    [Trait("Fatia", "E4")]
    public class ReexecutarImagemE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10;
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId);

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private sealed class OpcoesFalsas(bool reaproveitarNoQa) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada => true;
            public bool ReaproveitarArtefatoNoQa { get; } = reaproveitarNoQa;
        }

        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IFilaAmbienteRepositorio _fila = Substitute.For<IFilaAmbienteRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IOrquestradorDoFluxo _falso = Substitute.For<IOrquestradorDoFluxo>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ReexecutarImagemE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _pedidas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _usuario.Id.Returns("sub-bia");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), PessoaId));
            _falso.ReexecutarAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(Task.FromResult(Result.Sucesso()));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private const long QaEtapaId = 301;

        private OrquestradorDoFluxo Orquestrador(bool reaproveitarNoQa = false)
            => new(new OpcoesFalsas(reaproveitarNoQa), _ocupacoes, _fila, _acoes, _entregas, _projetos, _uow, _auditoria, _publicador, new RelogioFixo(T0.AddHours(2)), _consultas);

        // Evidência de que a imagem existe: o qa do Fluxo chegou ao deploy (aguardando-aprovacao) ou tem Deploy concluído.
        private void QaDeployado()
        {
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            qa.AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
        }

        private EtapaFluxoEntity Falhou(EtapaDoFluxo etapa)
        {
            var e = _fluxo.Etapa(etapa);
            e.IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            e.AplicarStatusDaPipeline("failed", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            return e;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private ReexecutarEtapaHandler Handler() => new(_entregas, _autorizacao, _pessoas, _falso, _uow, _usuario);

        private void VerbosAuditados(string trecho)
            => _auditoria.Received(1).Registrar("Fluxo", _fluxo.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Verbo != null && d.Verbo.Contains(trecho)));


        [Theory, DisplayName("27: com evidência de build (qa deployado), hml e prd reaproveitam a imagem; qa só com a chave ligada e Deploy concluído anterior; reconstruir vence")]
        [InlineData(EtapaDoFluxo.Hml, false, false, true)]
        [InlineData(EtapaDoFluxo.Prd, false, false, true)]
        [InlineData(EtapaDoFluxo.Qa, false, false, false)]   // chave desligada: o qa reconstrói
        [InlineData(EtapaDoFluxo.Qa, true, false, true)]     // chave ligada e Deploy concluído anterior
        [InlineData(EtapaDoFluxo.Hml, true, true, false)]
        [InlineData(EtapaDoFluxo.Qa, true, true, false)]
        [InlineData(EtapaDoFluxo.Prd, false, true, false)]
        public async Task ComEvidenciaDeBuild(EtapaDoFluxo etapa, bool reaproveitarNoQa, bool reconstruir, bool reaproveita)
        {
            _fluxo.RegistrarSha(Sha).IsSuccess.Should().BeTrue();
            Id(_fluxo.Etapa(EtapaDoFluxo.Qa), QaEtapaId);
            if (etapa == EtapaDoFluxo.Qa)
                _consultas.TemDeployConcluidoAsync(QaEtapaId, Arg.Any<CancellationToken>()).Returns(true);
            else
                QaDeployado();
            var e = Falhou(etapa);

            var r = await Orquestrador(reaproveitarNoQa).ReexecutarAsync(Contexto, _fluxo, e, Ct, reconstruir);

            r.IsSuccess.Should().BeTrue();
            _pedidas.Should().ContainSingle().Which.Comentario.Should().Be(reaproveita ? "reaproveitar-imagem" : "reconstruir-imagem");
            VerbosAuditados(reaproveita ? "só publicando de novo" : "rodando o fluxo inteiro de novo");
        }

        [Fact, DisplayName("27: qa com a chave ligada mas build quebrado (Sha da abertura, sem deploy concluído): reconstrói (fluxo)")]
        public async Task QaComChaveLigadaEBuildQuebrado()
        {
            _fluxo.RegistrarSha(Sha).IsSuccess.Should().BeTrue();
            Id(_fluxo.Etapa(EtapaDoFluxo.Qa), QaEtapaId);
            var e = Falhou(EtapaDoFluxo.Qa);

            (await Orquestrador(reaproveitarNoQa: true).ReexecutarAsync(Contexto, _fluxo, e, Ct)).IsSuccess.Should().BeTrue();

            _pedidas.Should().ContainSingle().Which.Comentario.Should().Be("reconstruir-imagem");
            VerbosAuditados("rodando o fluxo inteiro de novo");
        }

        [Fact, DisplayName("27: prd depois do Atalho (qa e hml puladas, build falhou) com Sha preenchido e sem evidência: reconstrói (fluxo)")]
        public async Task PrdAposAtalhoSemBuild()
        {
            _fluxo.RegistrarSha(Sha).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("Chefe", "incidente", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            var e = Falhou(EtapaDoFluxo.Prd);

            (await Orquestrador().ReexecutarAsync(Contexto, _fluxo, e, Ct)).IsSuccess.Should().BeTrue();

            _pedidas.Should().ContainSingle().Which.Comentario.Should().Be("reconstruir-imagem");
        }

        [Theory, DisplayName("27: sem Sha e sem evidência o Reexecutar reconstrói a imagem em qualquer Etapa, mesmo com a chave do qa ligada")]
        [InlineData(EtapaDoFluxo.Qa)]
        [InlineData(EtapaDoFluxo.Hml)]
        [InlineData(EtapaDoFluxo.Prd)]
        public async Task SemEvidencia(EtapaDoFluxo etapa)
        {
            var e = Falhou(etapa);

            (await Orquestrador(reaproveitarNoQa: true).ReexecutarAsync(Contexto, _fluxo, e, Ct)).IsSuccess.Should().BeTrue();

            _pedidas.Should().ContainSingle().Which.Comentario.Should().Be("reconstruir-imagem");
            VerbosAuditados("rodando o fluxo inteiro de novo");
        }

        [Theory, DisplayName("27: reconstruir: true só para Aprovador técnico ou MOR (Publicador sem esse papel recebe 403); sem reconstruir o Publicador passa")]
        [InlineData(false, new[] { PapelAplicacao.Publicador }, true, false)]
        [InlineData(false, new[] { PapelAplicacao.Publicador }, false, true)]
        [InlineData(false, new[] { PapelAplicacao.Publicador, PapelAplicacao.AprovadorTecnico }, true, true)]
        [InlineData(true, new PapelAplicacao[0], true, true)]
        [InlineData(false, new[] { PapelAplicacao.AprovadorTecnico }, true, false)]
        // Decisão da review r9: na prd reconstruir exige poder reexecutar a Etapa (Publicador) E Aprovador técnico, ou MOR; Aprovador técnico puro não.
        public async Task ReconstruirExigeAprovadorTecnicoOuMor(bool mor, PapelAplicacao[] papeis, bool reconstruir, bool pode)
        {
            Entrar(mor, papeis);

            var r = await Handler().Handle(new ReexecutarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "prd", reconstruir), Ct);

            r.IsSuccess.Should().Be(pode);
            if (pode)
                await _falso.Received(1).ReexecutarAsync(Contexto, _fluxo, _fluxo.Etapa(EtapaDoFluxo.Prd), Arg.Any<CancellationToken>(), reconstruir);
            else
            {
                r.Errors[0].Code.Should().Be("aprovacao.sem-permissao");
                r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
                await _falso.DidNotReceiveWithAnyArgs().ReexecutarAsync(default!, default!, default!, default, default);
            }
        }
    }
}
