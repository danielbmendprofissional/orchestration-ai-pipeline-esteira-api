using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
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
    // E6.5 (critérios 17 e 19): a leitura da Entrega traz, com Features:E6, por Fluxo `cancelamento` e `rollback`, por Fatia `comContract`, em
    // `permissoes` podeCancelar/podeReverter/podeVoltarEntrega (+ motivoDeNaoPoder) e os estados `em-rollback` (Fluxo e Entrega). Desligada: nada disso.
    [Trait("Fatia", "E6")]
    public class ObterEntregaCancelamentoERollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10, FluxoId = 30, EntregaId = 20;
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";

        private sealed class OpcoesFalsas(bool e6) : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada => true;
            public bool E4Ligada => true;
            public bool E6Ligada { get; } = e6;
        }

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUrlDoGitLab _gitlab = Substitute.For<IUrlDoGitLab>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ObterEntregaCancelamentoERollbackE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true, ComContract: true), new FatiaDaEntrega("B9", false)])], T0).Value, EntregaId);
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


        // E6 review: o Fluxo anterior já publicado do Projeto (o alvo do rollback; sem ele o botão some com rollback.sem-versao-anterior).
        private FluxoEntity Anterior()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, Id(PessoaEntity.Criar("sub-o", "O", "o@x.com", T0), 5),
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("A1", false)])], T0.AddDays(-1)).Value, 19);
            var anterior = Id(entrega.Fluxos[0], 29);
            anterior.RegistrarSha(new string('b', 40));
            anterior.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0);
            anterior.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1));
            return anterior;
        }
        private OrquestracaoDaLeitura? _orquestracao;

        private async Task<EntregaDto> Ler(bool e6, params RollbackDoProjetoEntity[] rollbacks) => await Ler(e6, null, rollbacks);

        private async Task<EntregaDto> Ler(bool e6, IReadOnlyList<FluxoEntity>? doProjeto, params RollbackDoProjetoEntity[] rollbacks)
        {
            _query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(ProjetoId, Guid.NewGuid(), "api", "g/api")], Rollbacks: rollbacks, FluxosDosProjetos: doProjeto, Orquestracao: _orquestracao));
            var opcoes = new OpcoesFalsas(e6);
            var handler = new ObterEntregaHandler(_query, _autorizacao, _gitlab, _pessoas, _usuario, opcoes, opcoes);

            var r = await handler.Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value;
        }

        private static RollbackDoProjetoEntity Rollback(bool contractIgnorado = false)
            => Id(RollbackDoProjetoEntity.Pedir(ProjetoId, EntregaId, FluxoId, 29, Sha, "motivo do rollback", "sub-9", "Beltrano", T0.AddHours(1),
                contractIgnorado, contractIgnorado ? "motivo do contract" : null).Value, 500);

        [Fact, DisplayName("14/19: Fluxo revertido com o Projeto em rollback: Fluxo e Entrega em em-rollback, e `rollback` com estado, shaAlvo, motivo, por e contractIgnorado")]
        public async Task EmRollback()
        {
            ConcluirProducao();
            _fluxo.RegistrarReversao(500, T0.AddHours(1)).IsSuccess.Should().BeTrue();

            var e = await Ler(true, Rollback(contractIgnorado: true));

            e.Estado.Should().Be("em-rollback");
            var f = e.Fluxos.Single();
            f.Estado.Should().Be("em-rollback");
            f.Rollback.Should().Be(new RollbackDoFluxoDto("pedido", Sha, "motivo do rollback", "Beltrano", true));
        }

        [Fact, DisplayName("o rollback traz o link da pipeline da Ação `reverter` mais recente do Fluxo")]
        public async Task LinkDaPipelineDoRollback()
        {
            ConcluirProducao();
            _fluxo.RegistrarReversao(500, T0.AddHours(1)).IsSuccess.Should().BeTrue();
            var acao = Id(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1, 4, T0, shaAlvo: Sha).Value, 900);
            acao.RegistrarPipeline(777);
            _orquestracao = new OrquestracaoDaLeitura([], [], [], new Dictionary<long, Guid>(), Reversoes: [acao]);

            var f = (await Ler(true, Rollback())).Fluxos.Single();

            f.Rollback!.PipelineUrl.Should().Be("https://gitlab.exemplo.com/g/api/-/pipelines/777");
        }

        [Fact, DisplayName("14: rollback encerrado (a correção foi publicada) não deixa o Fluxo em em-rollback, mas segue na leitura")]
        public async Task Encerrado()
        {
            ConcluirProducao();
            _fluxo.RegistrarReversao(500, T0.AddHours(1)).IsSuccess.Should().BeTrue();
            var rollback = Rollback();
            rollback.Iniciar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            rollback.Concluir(T0.AddHours(3)).IsSuccess.Should().BeTrue();
            rollback.Encerrar(77, T0.AddHours(4)).IsSuccess.Should().BeTrue();

            var e = await Ler(true, rollback);

            e.Fluxos.Single().Estado.Should().NotBe("em-rollback");
            e.Estado.Should().NotBe("em-rollback");
            e.Fluxos.Single().Rollback!.Estado.Should().Be("concluido");
        }

        [Fact, DisplayName("2: Fluxo cancelado traz `cancelamento` (destino, motivo, por, em)")]
        public async Task Cancelado()
        {
            _fluxo.Cancelar(DestinoDoCodigo.Reverter, "motivo do cancelamento", "sub-c", "Cancelador", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();

            var f = (await Ler(true)).Fluxos.Single();

            f.Cancelamento.Should().Be(new CancelamentoDoFluxoDto("reverter", "motivo do cancelamento", "Cancelador", T0.AddMinutes(5)));
        }

        [Fact, DisplayName("1/17: por Fatia `comContract`; Publicador com o qa em andamento pode cancelar e não pode reverter (e diz o motivo)")]
        public async Task PermissoesAntesDaProducao()
        {
            var f = (await Ler(true)).Fluxos.Single();

            f.Fatias.Select(x => (x.Codigo, x.ComContract)).Should().Equal(("B2", (bool?)true), ("B9", (bool?)false));
            f.Permissoes.PodeCancelar.Should().BeTrue();
            f.Permissoes.PodeReverter.Should().BeFalse();
            f.Permissoes.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.fluxo-invalido");
        }

        [Fact, DisplayName("17: com a prd concluída o Publicador pode reverter e não cancelar; Membro e Aprovador técnico não podem nenhum dos dois")]
        public async Task PermissoesDepoisDaProducao()
        {
            ConcluirProducao();

            // A Fatia B2 do fixture tem `contract`: só o MOR (Publicador) ainda vê o botão (E6 review, item 6).
            Acesso(true, PapelAplicacao.Publicador);
            var publicador = (await Ler(true, [Anterior(), _fluxo])).Fluxos.Single().Permissoes;
            Acesso(false, PapelAplicacao.Membro, PapelAplicacao.AprovadorTecnico);
            var semAcao = (await Ler(true)).Fluxos.Single().Permissoes;

            (publicador.PodeReverter, publicador.PodeCancelar).Should().Be((true, false));
            (semAcao.PodeReverter, semAcao.PodeCancelar).Should().Be((false, false));
            semAcao.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("acesso.papel-insuficiente");
        }

        [Fact, DisplayName("14/17: Projeto já em rollback: ninguém reverte de novo (rollback.ja-em-rollback)")]
        public async Task JaEmRollback()
        {
            ConcluirProducao();

            var p = (await Ler(true, Rollback())).Fluxos.Single().Permissoes;

            p.PodeReverter.Should().BeFalse();
            p.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.ja-em-rollback");
        }

        [Fact, DisplayName("19: sem Features:E6 a leitura não traz nenhum campo novo (nem no JSON)")]
        public async Task Desligada()
        {
            ConcluirProducao();
            _fluxo.RegistrarReversao(500, T0.AddHours(1)).IsSuccess.Should().BeTrue();

            var e = await Ler(false, Rollback());

            e.Estado.Should().NotBe("em-rollback");
            var json = JsonSerializer.Serialize(e, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            foreach (var campo in new[] { "cancelamento", "rollback", "comContract", "podeCancelar", "podeReverter", "podeVoltarEntrega", "motivoDeNaoPoder" })
                json.Should().NotContain($"\"{campo}\"");
        }
    }
}
