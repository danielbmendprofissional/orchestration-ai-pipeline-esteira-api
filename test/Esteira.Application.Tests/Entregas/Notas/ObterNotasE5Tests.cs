using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.2 (critérios 2 e 15): GET notas nos três estados e as permissões. Papel qualquer na Aplicação (ou MOR) lê.
    [Trait("Fatia", "E5")]
    public class ObterNotasE5Tests
    {
        private const long AppId = 7, FluxoIdBanco = 30;
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IEntregaQuery _entregas = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly INotasQuery _notas = Substitute.For<INotasQuery>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ObterNotasE5Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoIdBanco);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);

            _entregas.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(_entrega, Guid.NewGuid(), "App", "Fulano", []));
            _notas.ObterAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(new NotasLidas([], null));
            Entrar(false, PapelAplicacao.Membro);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private void HmlComecou() => _fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();

        private Task<Esteira.Domain.Common.Resultados.Result<NotasDoFluxoDto>> Chamar(Guid? fluxoId = null, Guid? entregaId = null)
            => new ObterNotasHandler(_entregas, _autorizacao, _notas).Handle(new ObterNotasQuery(entregaId ?? _entrega.PublicId, fluxoId ?? _fluxo.PublicId), Ct);

        [Fact, DisplayName("15: antes de a Etapa hml começar o estado é indisponivel, sem Notas e sem botões")]
        public async Task Indisponivel()
        {
            var r = await Chamar();

            r.IsSuccess.Should().BeTrue();
            r.Value.Estado.Should().Be("indisponivel");
            r.Value.Notas.Should().BeEmpty();
            r.Value.Permissoes.Should().Be(new PermissoesDasNotasDto(false, false));
            r.Value.MudancasTecnicas.Should().BeNull();
        }

        [Fact, DisplayName("2: hml começou e a primeira geração não completou: estado pendente, Membro pode gerar e editar")]
        public async Task Pendente()
        {
            HmlComecou();

            var r = await Chamar();

            r.Value.Estado.Should().Be("pendente");
            r.Value.Notas.Should().BeEmpty();
            r.Value.Permissoes.Should().Be(new PermissoesDasNotasDto(true, true));
        }

        [Fact, DisplayName("1: Fluxo com a geração completa: estado pronta com as Notas (origem, editor e versão) e sem botão Gerar")]
        public async Task Pronta()
        {
            HmlComecou();
            _fluxo.MarcarNotasGeradas(T0);
            var b2 = NotaDeEntregaEntity.Criar(FluxoIdBanco, "B2", "Result pattern", "texto gerado", T0).Value;
            var b3 = NotaDeEntregaEntity.Criar(FluxoIdBanco, "B3", "Sessão", "texto", T0).Value;
            b3.Editar("texto editado", "sub-9", "Beto", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
            _notas.ObterAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(new NotasLidas([b2, b3], null));

            var r = await Chamar();

            r.Value.Estado.Should().Be("pronta");
            r.Value.Notas.Should().Equal(
                new NotaDto("B2", "Result pattern", "texto gerado", "gerada", null, null, 1),
                new NotaDto("B3", "Sessão", "texto editado", "editada", "Beto", T0.AddMinutes(5), 2));
            r.Value.Permissoes.Should().Be(new PermissoesDasNotasDto(true, false));
        }

        [Fact, DisplayName("Mudanças técnicas: lê o insumo do CI do Fluxo se existir; sem insumo é nulo")]
        public async Task MudancasTecnicas()
        {
            HmlComecou();
            var insumo = InsumoDasNotasEntity.Criar(FluxoIdBanco,
                [new EndpointMudado("GET", "/api/v1/x", "adicionado", "novo")], [new RotaMudada("/entregas", "alterado")],
                [new ScreenshotDaRota("/entregas", "https://img.example/a.png")], T0).Value;
            _notas.ObterAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(new NotasLidas([], insumo));

            var r = await Chamar();

            r.Value.MudancasTecnicas.Should().BeEquivalentTo(new MudancasTecnicasDto(
                [new EndpointMudadoDto("GET", "/api/v1/x", "adicionado", "novo")], [new RotaMudadaDto("/entregas", "alterado")],
                [new ScreenshotDto("/entregas", "https://img.example/a.png")], T0));
        }

        [Theory, DisplayName("Permissões por papel: só Membro, Aprovador técnico e MOR editam e geram; os outros papéis só leem")]
        [InlineData(PapelAplicacao.Membro, false, true)]
        [InlineData(PapelAplicacao.AprovadorTecnico, false, true)]
        [InlineData(PapelAplicacao.Publicador, false, false)]
        [InlineData(PapelAplicacao.Analista, false, false)]
        public async Task PermissoesPorPapel(PapelAplicacao papel, bool mor, bool pode)
        {
            HmlComecou();
            Entrar(mor, papel);

            var r = await Chamar();

            r.IsSuccess.Should().BeTrue();
            r.Value.Permissoes.Should().Be(new PermissoesDasNotasDto(pode, pode));
        }

        [Fact, DisplayName("MOR sem papel lê e pode editar e gerar")]
        public async Task Mor()
        {
            HmlComecou();
            Entrar(true);

            var r = await Chamar();

            r.Value.Permissoes.Should().Be(new PermissoesDasNotasDto(true, true));
        }

        [Fact, DisplayName("Fluxo Superado: a leitura continua, mas sem botões de escrita")]
        public async Task Superado()
        {
            HmlComecou();
            _fluxo.Superar(99, T0).IsSuccess.Should().BeTrue();

            var r = await Chamar();

            r.IsSuccess.Should().BeTrue();
            r.Value.Permissoes.Should().Be(new PermissoesDasNotasDto(false, false));
        }

        [Fact, DisplayName("Sem papel na Aplicação (e sem MOR), Entrega ou Fluxo inexistente respondem o mesmo 404")]
        public async Task NaoEncontrada()
        {
            Entrar(false);
            var semPapel = await Chamar();
            Entrar(false, PapelAplicacao.Membro);
            var semFluxo = await Chamar(fluxoId: Guid.NewGuid());
            var semEntrega = await Chamar(entregaId: Guid.NewGuid());

            foreach (var r in new[] { semPapel, semFluxo, semEntrega })
                r.Errors.Should().ContainSingle().Which.Code.Should().Be("entrega.nao-encontrada");
        }
    }
}
