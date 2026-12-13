using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.3 (critérios 8 a 13): editar e regenerar uma Nota. Papéis, versão, texto inválido, Superado, auditoria sem o texto e corrida (token).
    [Trait("Fatia", "E5")]
    public class EditarERegenerarNotaE5Tests
    {
        private const long AppId = 7, FluxoIdBanco = 30;
        private const string Texto = "Texto do editor";
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IGeradorDeNotas _gerador = Substitute.For<IGeradorDeNotas>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;
        private readonly NotaDeEntregaEntity _nota;
        private readonly List<(object? Antes, object? Depois, DadosDoRegistro Dados)> _registros = [];

        public EditarERegenerarNotaE5Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoIdBanco);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);
            _fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();

            _nota = Id(NotaDeEntregaEntity.Criar(FluxoIdBanco, "B2", "Result pattern", "Erros viram Result.", T0).Value, 50);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _notas.ObterPorCodigoAsync(FluxoIdBanco, "B2", Arg.Any<CancellationToken>()).Returns(_nota);
            _gerador.MontarAsync(AppId, "B2", Arg.Any<CancellationToken>())
                .Returns(Result<NotaMontada>.Sucesso(new NotaMontada("Result pattern", "Erros viram Result.")));
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => _registros.Add((c.ArgAt<object?>(3), c.ArgAt<object?>(4), c.ArgAt<DadosDoRegistro>(5))));
            Entrar(false, PapelAplicacao.Membro);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private Task<Result> Editar(string? texto = Texto, int? versao = 1, string codigo = "B2", Guid? fluxoId = null)
            => new EditarNotaHandler(_entregas, _autorizacao, _notas, _uow, _auditoria, _usuario, TimeProvider.System)
                .Handle(new EditarNotaCommand(_entrega.PublicId, fluxoId ?? _fluxo.PublicId, codigo, texto, versao), Ct);

        private Task<Result> Regenerar(string codigo = "B2", Guid? fluxoId = null)
            => new RegenerarNotaHandler(_entregas, _autorizacao, _notas, _gerador, _uow, _auditoria, _usuario)
                .Handle(new RegenerarNotaCommand(_entrega.PublicId, fluxoId ?? _fluxo.PublicId, codigo), Ct);

        private void Editada() => _nota.Editar("editado antes", "sub-1", "Fulano", T0).IsSuccess.Should().BeTrue();

        private static void Erro(Result r, string codigo, TipoErro tipo)
            => r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == codigo && e.Type == tipo);

        [Fact, DisplayName("8: Membro salva com a versão atual: grava origem editada, quem e quando, sobe a versão e salva")]
        public async Task Edita()
        {
            var r = await Editar();

            r.IsSuccess.Should().BeTrue();
            _nota.Texto.Should().Be(Texto);
            _nota.Origem.Should().Be(OrigemDaNota.Editada);
            _nota.Versao.Should().Be(2);
            _nota.EditadaPorSub.Should().Be("sub-9");
            _nota.EditadaPorNome.Should().Be("Beto");
            _nota.EditadaEm.Should().NotBeNull();
            await _uow.Received(1).SaveChangesAsync();
        }

        [Theory, DisplayName("8/12: Aprovador técnico e MOR também editam")]
        [InlineData(PapelAplicacao.AprovadorTecnico, false)]
        [InlineData(PapelAplicacao.Publicador, true)]
        public async Task OutrosQueEditam(PapelAplicacao papel, bool mor)
        {
            Entrar(mor, papel);

            (await Editar()).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("8: editar grava RegistroAuditoria (quem, Fluxo, Fatia) sem o texto, em lugar nenhum do registro")]
        public async Task AuditaEditarSemTexto()
        {
            await Editar();

            _auditoria.Received(1).Registrar("NotaDeEntrega", _nota.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>());
            var (antes, depois, dados) = _registros.Should().ContainSingle().Subject;
            dados.AplicacaoId.Should().Be(AppId);
            dados.ObjetoCodigo.Should().Be("B2");
            dados.UsuarioNome.Should().Be("Beto");
            var tudo = JsonSerializer.Serialize(antes) + JsonSerializer.Serialize(depois) + dados;
            tudo.Should().Contain(_fluxo.PublicId.ToString());
            tudo.Should().NotContain(Texto).And.NotContain("Erros viram Result.");
        }

        [Theory, DisplayName("9: texto vazio, só espaços, ausente ou com 4001: 422 notas.texto-invalido e nada gravado")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public async Task TextoInvalido(string? texto)
        {
            var r = await Editar(texto);

            Erro(r, "notas.texto-invalido", TipoErro.Failure);
            _nota.Versao.Should().Be(1);
            _nota.Texto.Should().Be("Erros viram Result.");
            await _uow.DidNotReceive().SaveChangesAsync();
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default);
        }

        [Fact, DisplayName("9: 4001 caracteres recusa e 4000 aceita")]
        public async Task Limite()
        {
            Erro(await Editar(new string('a', 4001)), "notas.texto-invalido", TipoErro.Failure);
            (await Editar(new string('a', 4000))).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("8/10: versão desatualizada ou ausente: 409 notas.conflito-de-edicao, sem gravar")]
        [InlineData(2)]
        [InlineData(0)]
        [InlineData(null)]
        public async Task VersaoErrada(int? versao)
        {
            var r = await Editar(versao: versao);

            Erro(r, "notas.conflito-de-edicao", TipoErro.Conflict);
            _nota.Texto.Should().Be("Erros viram Result.");
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("10: a corrida estoura o token no SaveChanges: 409 notas.conflito-de-edicao (nunca exceção) e o rastreio é descartado")]
        public async Task EditarCorrida()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());

            var r = await Editar();

            Erro(r, "notas.conflito-de-edicao", TipoErro.Conflict);
            _uow.Received(1).DescartarRastreamento();
        }

        [Theory, DisplayName("12: Publicador e Analista recebem 403 acesso.papel-insuficiente ao editar e regenerar")]
        [InlineData(PapelAplicacao.Publicador)]
        [InlineData(PapelAplicacao.Analista)]
        public async Task SemPermissao(PapelAplicacao papel)
        {
            Entrar(false, papel);

            Erro(await Editar(), "acesso.papel-insuficiente", TipoErro.Forbidden);
            Erro(await Regenerar(), "acesso.papel-insuficiente", TipoErro.Forbidden);
            _nota.Versao.Should().Be(1);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("Sem papel nenhum ou Fluxo inexistente: 404 entrega.nao-encontrada, igual nos dois, em editar e regenerar")]
        public async Task NaoEncontrada()
        {
            Entrar(false);
            var semPapel = new[] { await Editar(), await Regenerar() };
            Entrar(false, PapelAplicacao.Membro);
            var semFluxo = new[] { await Editar(fluxoId: Guid.NewGuid()), await Regenerar(fluxoId: Guid.NewGuid()) };

            foreach (var r in semPapel.Concat(semFluxo))
                Erro(r, "entrega.nao-encontrada", TipoErro.NotFound);
        }

        [Fact, DisplayName("13: Fluxo Superado recusa editar e regenerar com 409 notas.fluxo-superado")]
        public async Task Superado()
        {
            _fluxo.Superar(99, T0).IsSuccess.Should().BeTrue();

            Erro(await Editar(), "notas.fluxo-superado", TipoErro.Conflict);
            Erro(await Regenerar(), "notas.fluxo-superado", TipoErro.Conflict);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("Nota inexistente (Fatia sem Nota): 404 notas.nao-encontrada em editar e regenerar")]
        public async Task NotaInexistente()
        {
            Erro(await Editar(codigo: "B9"), "notas.nao-encontrada", TipoErro.NotFound);
            Erro(await Regenerar("B9"), "notas.nao-encontrada", TipoErro.NotFound);
        }

        [Fact, DisplayName("Código da Fatia em minúsculo acha a Nota (maiúsculo no banco)")]
        public async Task CodigoEmMinusculo()
        {
            (await Editar(codigo: "b2")).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("11: Regenerar volta ao texto montado, origem gerada, versão + 1, limpa quem editou e salva")]
        public async Task Regenera()
        {
            Editada();
            _gerador.MontarAsync(AppId, "B2", Arg.Any<CancellationToken>())
                .Returns(Result<NotaMontada>.Sucesso(new NotaMontada("Novo título", "Texto remontado")));

            var r = await Regenerar();

            r.IsSuccess.Should().BeTrue();
            _nota.Titulo.Should().Be("Novo título");
            _nota.Texto.Should().Be("Texto remontado");
            _nota.Origem.Should().Be(OrigemDaNota.Gerada);
            _nota.Versao.Should().Be(3);
            _nota.EditadaPorSub.Should().BeNull();
            await _uow.Received(1).SaveChangesAsync();
        }

        [Fact, DisplayName("11: regenerar grava RegistroAuditoria sem o texto (nem o editado, nem o montado)")]
        public async Task AuditaRegenerarSemTexto()
        {
            Editada();
            _gerador.MontarAsync(AppId, "B2", Arg.Any<CancellationToken>())
                .Returns(Result<NotaMontada>.Sucesso(new NotaMontada("Novo título", "Texto remontado")));

            await Regenerar();

            _auditoria.Received(1).Registrar("NotaDeEntrega", _nota.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>());
            var (antes, depois, dados) = _registros.Should().ContainSingle().Subject;
            dados.ObjetoCodigo.Should().Be("B2");
            var tudo = JsonSerializer.Serialize(antes) + JsonSerializer.Serialize(depois) + dados;
            tudo.Should().Contain(_fluxo.PublicId.ToString());
            tudo.Should().NotContain("editado antes").And.NotContain("Texto remontado");
        }

        [Fact, DisplayName("11: GitLab fora ao regenerar: 503 notas.leitura-indisponivel e a Nota não muda")]
        public async Task GitLabFora()
        {
            Editada();
            _gerador.MontarAsync(AppId, "B2", Arg.Any<CancellationToken>()).Returns(Result<NotaMontada>.Falha(NotasErros.LeituraIndisponivel));

            var r = await Regenerar();

            Erro(r, "notas.leitura-indisponivel", TipoErro.Unavailable);
            _nota.Texto.Should().Be("editado antes");
            _nota.Origem.Should().Be(OrigemDaNota.Editada);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("10: regenerar perde a corrida do token: 409 notas.conflito-de-edicao (nunca exceção)")]
        public async Task RegenerarCorrida()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());

            Erro(await Regenerar(), "notas.conflito-de-edicao", TipoErro.Conflict);
            _uow.Received(1).DescartarRastreamento();
        }
    }
}
