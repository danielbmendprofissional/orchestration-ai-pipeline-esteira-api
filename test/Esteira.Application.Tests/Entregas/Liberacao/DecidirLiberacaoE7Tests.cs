using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.2 (critérios 4 a 8 e 17): IControleDeFlags.DecidirLiberacaoAsync com repositórios falsos.
    // Entrega com dois Projetos (api 10 e front 11, o front depende da api): B2 (api + frontend, com flag), B3 (só api, com flag), B5 (só front, com flag), B9 (só api, sem flag).
    [Trait("Fatia", "E7")]
    public class DecidirLiberacaoE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10, Front = 11;

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;
        private readonly Dictionary<string, LiberacaoDaFatiaEntity> _lib = [];
        private readonly Dictionary<(long, string), NotaDeEntregaEntity> _notasPorFluxo = [];
        private readonly List<AcaoBotEntity> _acoesAdicionadas = [];
        private readonly List<FlagDoAmbienteEntity> _flagsAdicionados = [];
        private readonly List<(string Entidade, object? Depois, DadosDoRegistro Dados)> _auditado = [];
        private readonly List<FlagDoAmbienteEntity> _flagsDoBanco = [];
        private long _proximoIdAcao = 500;
        private readonly Guid _apiPublico, _frontPublico;

        public DecidirLiberacaoE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 2);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), Front);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", true), new FatiaDaEntrega("B9", false)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B5", true)])
            ], T0).Value, EntregaId);
            Id(_entrega.Fluxos[0], 30);
            Id(_entrega.Fluxos[1], 31);
            foreach (var f in _entrega.Fluxos)
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(f, EntregaId);

            (_apiPublico, _frontPublico) = (api.PublicId, front.PublicId);

            _opcoes.E7Ligada.Returns(true);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([api, front]);
            Dependencias((Front, Api));

            Semear("B2", semFlag: false);
            Semear("B3", semFlag: false);
            Semear("B9", semFlag: true);
            _liberacoes.ObterAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _lib.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.ListarFlagsDeProducaoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns([]);
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _flagsDoBanco.FirstOrDefault(f => f.ProjetoId == c.ArgAt<long>(0) && f.CodigoFatia == c.ArgAt<string>(1)));
            _liberacoes.When(l => l.AdicionarFlagAsync(Arg.Any<FlagDoAmbienteEntity>(), Arg.Any<CancellationToken>()))
                .Do(c => _flagsAdicionados.Add(c.ArgAt<FlagDoAmbienteEntity>(0)));

            _acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c => _acoesAdicionadas.Add(c.ArgAt<AcaoBotEntity>(0)));
            // O Id vem do banco no SaveChanges (a Ação dependente aponta para a de que depende).
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in _acoesAdicionadas.Where(a => a.Id == 0))
                    Id(a, _proximoIdAcao++);
                return 1;
            });
            _notas.ObterPorCodigoAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _notasPorFluxo.GetValueOrDefault((c.ArgAt<long>(0), c.ArgAt<string>(1))));
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => _auditado.Add((c.ArgAt<string>(0), c.ArgAt<object?>(4), c.ArgAt<DadosDoRegistro>(5))));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Dependencias(params (long Projeto, long DependeDe)[] arestas)
            => _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns(arestas.Select(a => DependenciaProjetoEntity.Criar(a.Projeto, a.DependeDe).Value).ToList());

        private void Semear(string codigo, bool semFlag, EstadoLiberacao estado = EstadoLiberacao.Aguardando, long entregaId = EntregaId)
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, entregaId, codigo, semFlag, T0);
            if (!semFlag && estado == EstadoLiberacao.Liberando)
                l.Decidir("sub-0", "Outro", T0);
            _lib[codigo] = l;
        }

        private void Publicar()
        {
            foreach (var f in _entrega.Fluxos)
                Concluir(f);
        }

        private static void Concluir(FluxoEntity f)
        {
            f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0).IsSuccess.Should().BeTrue();
            f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
        }

        private NotaDeEntregaEntity SemearNota(long fluxoId, string codigo)
        {
            var nota = NotaDeEntregaEntity.Criar(fluxoId, codigo, "Titulo", "Texto", T0).Value;
            _notasPorFluxo[(fluxoId, codigo)] = nota;
            return nota;
        }

        private static ContextoDaLiberacao Contexto() => new(AppId, 3, "sub-9", "Beto", false);

        private ControleDeFlags Controle()
            => new(_opcoes, _liberacoes, new Relogio(), _projetos, _acoes, _notas, _uow, _auditoria, _publicador);

        private Task<Result> Decidir(params string[] fatias) => Controle().DecidirLiberacaoAsync(_entrega, fatias, Contexto(), Ct);

        private Task<Result> Reter(string fatia, Guid projeto, params string[] fatias)
            => Controle().DecidirLiberacaoAsync(_entrega, fatias, Contexto() with { Retidos = [new ProjetoRetido(fatia, projeto)] }, Ct);

        [Fact, DisplayName("ADR-0029: só na API, o flag do front nasce desligado, sem Ação para ele")]
        public async Task FrontFicaParaDepois()
        {
            Publicar();

            (await Reter("B2", _frontPublico, "B2")).IsSuccess.Should().BeTrue();

            _flagsAdicionados.Should().ContainSingle(f => f.ProjetoId == Front && !f.Ligado && f.Estado == EstadoDoFlag.Aplicado);
            _flagsAdicionados.Should().ContainSingle(f => f.ProjetoId == Api && f.Ligado);
            _acoesAdicionadas.Should().ContainSingle().Which.ProjetoId.Should().Be(Api);
        }

        [Fact, DisplayName("ADR-0029: não dá para liberar só o front")]
        public async Task SoOFrontNaoPode()
        {
            Publicar();

            (await Reter("B2", _apiPublico, "B2")).Errors.Single().Code.Should().Be("liberacao.so-o-front-pode-ficar");

            NadaGravado();
        }

        [Fact, DisplayName("ADR-0029: Liberada em parte libera depois o resto, mas não exclui; desligar tudo volta a aguardar")]
        public void EstadosDaLiberadaEmParte()
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B2", false, T0);
            l.Decidir("sub", "Beto", T0).IsSuccess.Should().BeTrue();

            l.MarcarLiberada(T0, emParte: true).IsSuccess.Should().BeTrue();

            l.Estado.Should().Be(EstadoLiberacao.LiberadaEmParte);
            l.PodeExcluir().IsSuccess.Should().BeFalse();
            l.PodeLiberarDepois().IsSuccess.Should().BeTrue();
            l.Desligar().IsSuccess.Should().BeTrue();
            l.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        private void NadaGravado()
        {
            _acoesAdicionadas.Should().BeEmpty();
            _flagsAdicionados.Should().BeEmpty();
            _auditado.Should().BeEmpty();
            _lib.Values.Where(l => l.Estado == EstadoLiberacao.Liberando).Should().BeEmpty();
            _entrega.LiberacaoDecididaEm.Should().BeNull();
        }

        [Fact, DisplayName("4: Fatia B3 (só api) vira liberando, com flag ligado e aplicando, Nota travada, decisão gravada e Ação Liberar da api")]
        public async Task DecideUmaFatiaDeUmProjeto()
        {
            Publicar();
            var nota = SemearNota(30, "B3");
            var outra = SemearNota(30, "B9");

            var r = await Decidir("B3");

            r.IsSuccess.Should().BeTrue();
            var lib = _lib["B3"];
            (lib.Estado, lib.DecididaPorSub, lib.DecididaPorNome, lib.DecididaEm).Should().Be((EstadoLiberacao.Liberando, "sub-9", "Beto", (DateTime?)T0.AddMinutes(30)));
            var flag = _flagsAdicionados.Should().ContainSingle().Subject;
            (flag.ProjetoId, flag.CodigoFatia, flag.Ligado, flag.Estado).Should().Be((Api, "B3", true, EstadoDoFlag.Aplicando));
            nota.TravadaEm.Should().NotBeNull();
            outra.TravadaEm.Should().BeNull();
            (_entrega.LiberacaoDecididaEm, _entrega.LiberacaoDecididaPorSub).Should().Be((T0.AddMinutes(30), "sub-9"));
            var acao = _acoesAdicionadas.Should().ContainSingle().Subject;
            (acao.Tipo, acao.ProjetoId, acao.FluxoId, acao.Ambiente, acao.Comentario, acao.DependeDeAcaoId, acao.PedidaPorPessoaId)
                .Should().Be((TipoAcaoBot.Liberar, Api, (long?)30, (AmbienteDeploy?)AmbienteDeploy.Producao, (string?)"B3", (long?)null, 3L));
            _entrega.EstadoComLiberacao([EstadoLiberacao.Liberando]).Estado.Should().Be(EstadoEntrega.EmAndamento);
        }

        [Fact, DisplayName("4: Fatia api + frontend gera uma Ação Liberar por Projeto; a do front depende da da api, que é a única pedida ao consumer")]
        public async Task DependenciaEntreAcoes()
        {
            Publicar();
            SemearNota(30, "B2");
            SemearNota(31, "B2");

            var r = await Decidir("B2");

            r.IsSuccess.Should().BeTrue();
            _acoesAdicionadas.Should().HaveCount(2);
            var daApi = _acoesAdicionadas.Single(a => a.ProjetoId == Api);
            var doFront = _acoesAdicionadas.Single(a => a.ProjetoId == Front);
            daApi.DependeDeAcaoId.Should().BeNull();
            doFront.DependeDeAcaoId.Should().Be(daApi.Id).And.NotBe(0);
            (daApi.Comentario, doFront.Comentario, doFront.FluxoId).Should().Be(("B2", "B2", (long?)31));
            _flagsAdicionados.Select(f => (f.ProjetoId, f.CodigoFatia)).Should().BeEquivalentTo([(Api, "B2"), (Front, "B2")]);
            _notasPorFluxo.Values.Should().OnlyContain(n => n.TravadaEm != null);

            var pedidas = _publicador.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IPublishEndpoint.Publish) && c.GetArguments()[0] is AcaoBotPedida)
                .Select(c => (AcaoBotPedida)c.GetArguments()[0]!).ToList();
            pedidas.Select(p => p.ChaveIdempotencia).Should().Equal(daApi.ChaveIdempotencia);
        }

        [Fact, DisplayName("4: Fatia que já tem flag (desligada, aplicada) no Projeto liga a mesma linha em vez de criar outra")]
        public async Task ReusaLinhaDoFlag()
        {
            Publicar();
            var existente = FlagDoAmbienteEntity.Criar(Api, "B3", false, "sub-0", T0);
            existente.MarcarAplicado(T0);
            _flagsDoBanco.Add(existente);

            (await Decidir("B3")).IsSuccess.Should().BeTrue();

            _flagsAdicionados.Should().BeEmpty();
            (existente.Ligado, existente.Estado).Should().Be((true, EstadoDoFlag.Aplicando));
        }

private async Task TornarDaEsteira(long projetoId)
        {
            var projeto = (await _projetos.ProjetosDaAplicacaoAsync(AppId, Ct)).Single(p => p.Id == projetoId);
            typeof(ProjetoEntity).GetProperty(nameof(ProjetoEntity.Caminho))!.SetValue(projeto, "g/esteira-frontend");
            projeto.DaPropriaEsteira.Should().BeTrue();
        }

        [Fact, DisplayName("23: Projeto da própria Esteira (ESTEIRA_FALLBACK) na Entrega: nenhuma Ação, flag nem dependência é gravada para ele; o outro Projeto segue")]
        public async Task ProjetoFallbackNaoGravaAcaoDeFlag()
        {
            await TornarDaEsteira(Front);
            Publicar();
            SemearNota(30, "B2");
            SemearNota(31, "B2");

            var r = await Decidir("B2");

            r.IsSuccess.Should().BeTrue();
            var acao = _acoesAdicionadas.Should().ContainSingle().Subject;
            (acao.ProjetoId, acao.DependeDeAcaoId).Should().Be((Api, (long?)null));
            _flagsAdicionados.Should().ContainSingle().Which.ProjetoId.Should().Be(Api);
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.Liberando);
        }

        [Fact, DisplayName("23: Fatia que só passa pelo Projeto da própria Esteira não grava Ação e fica liberada na hora")]
        public async Task FatiaSoDoFallbackFicaLiberada()
        {
            await TornarDaEsteira(Front);
            Publicar();
            Semear("B5", semFlag: false);

            var r = await Decidir("B5");

            r.IsSuccess.Should().BeTrue();
            _acoesAdicionadas.Should().BeEmpty();
            _flagsAdicionados.Should().BeEmpty();
            _lib["B5"].Estado.Should().Be(EstadoLiberacao.Liberada);
            _entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
        }

        [Fact, DisplayName("23: a trava de dependência ignora o Projeto da própria Esteira de que o outro depende")]
        public async Task TravaIgnoraFallback()
        {
            await TornarDaEsteira(Api);
            Publicar();
            SemearNota(31, "B2");

            var r = await Decidir("B2");

            r.IsSuccess.Should().BeTrue();
            var acao = _acoesAdicionadas.Should().ContainSingle().Subject;
            (acao.ProjetoId, acao.DependeDeAcaoId).Should().Be((Front, (long?)null));
        }

        [Fact, DisplayName("4: a decisão é auditada na categoria Liberação com a lista e o autor")]
        public async Task Audita()
        {
            Publicar();

            await Decidir("B3");

            var reg = _auditado.Should().ContainSingle().Subject;
            (reg.Entidade, reg.Dados.Categoria, reg.Dados.AplicacaoId).Should().Be(("Entrega", CategoriaAuditoria.Liberacao, (long?)AppId));
            System.Text.Json.JsonSerializer.Serialize(reg.Depois).Should().Contain("B3");
        }

        [Fact, DisplayName("5: lista vazia registra a decisão, encerra a Entrega e não grava Ação, flag nem trava Nota")]
        public async Task ListaVazia()
        {
            Publicar();
            var nota = SemearNota(30, "B3");

            var r = await Decidir();

            r.IsSuccess.Should().BeTrue();
            (_entrega.LiberacaoDecididaEm, _entrega.LiberacaoDecididaPorSub).Should().Be((T0.AddMinutes(30), "sub-9"));
            _entrega.EstadoComLiberacao([]).Estado.Should().Be(EstadoEntrega.Concluida);
            _entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
            _acoesAdicionadas.Should().BeEmpty();
            _flagsAdicionados.Should().BeEmpty();
            nota.TravadaEm.Should().BeNull();
            _lib.Values.Should().OnlyContain(l => l.Estado != EstadoLiberacao.Liberando);
            _auditado.Should().ContainSingle();
        }

        [Fact, DisplayName("6: Entrega com Fluxo vivo sem a prd concluida: 409 liberacao.entrega-nao-publicada, nada gravado")]
        public async Task NaoPublicada()
        {
            Concluir(_entrega.Fluxos[0]);

            var r = await Decidir("B3");

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.entrega-nao-publicada", TipoErro.Conflict));
            NadaGravado();
        }

        [Fact, DisplayName("6: segunda decisão na mesma Entrega: 409 liberacao.ja-decidida, nada novo gravado")]
        public async Task JaDecidida()
        {
            Publicar();
            (await Decidir()).IsSuccess.Should().BeTrue();
            _auditado.Clear();

            var r = await Decidir("B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.ja-decidida", TipoErro.Conflict));
            _acoesAdicionadas.Should().BeEmpty();
            _auditado.Should().BeEmpty();
        }

        [Theory, DisplayName("7: Fatia sem flag, inexistente ou já liberando: 422 liberacao.fatia-invalida e nada gravado")]
        [InlineData("B9")]
        [InlineData("B77")]
        public async Task FatiaInvalida(string codigo)
        {
            Publicar();

            var r = await Decidir("B3", codigo);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.fatia-invalida", TipoErro.Failure));
            NadaGravado();
        }

        [Fact, DisplayName("7: Fatia aguardando de outra Entrega: 422 liberacao.fatia-invalida")]
        public async Task FatiaDeOutraEntrega()
        {
            Publicar();
            Semear("B3", semFlag: false, entregaId: 99);

            var r = await Decidir("B3");

            r.Errors[0].Code.Should().Be("liberacao.fatia-invalida");
            NadaGravado();
        }

        [Fact, DisplayName("7: Fatia que já foi decidida (liberando): 422 liberacao.fatia-invalida")]
        public async Task FatiaJaLiberando()
        {
            Publicar();
            Semear("B3", semFlag: false, EstadoLiberacao.Liberando);

            var r = await Decidir("B3");

            r.Errors[0].Code.Should().Be("liberacao.fatia-invalida");
            // A própria Fatia semeada já está liberando; o resto não pode ter sido gravado.
            (_acoesAdicionadas.Count, _flagsAdicionados.Count, _auditado.Count, _entrega.LiberacaoDecididaEm).Should().Be((0, 0, 0, (DateTime?)null));
        }

        [Fact, DisplayName("7: Fatia api + frontend com um Fluxo ainda fora da produção: 409 liberacao.fluxos-incompletos e nada gravado")]
        public async Task FluxosIncompletos()
        {
            Concluir(_entrega.Fluxos[0]);

            var r = await Decidir("B2");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.fluxos-incompletos", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B2");
            NadaGravado();
        }

        [Fact, DisplayName("8: o Projeto de que o front depende tem a Fatia desligada e a decisão só leva o front: 409 flag.dependencia-nao-liberada, nada gravado")]
        public async Task DependenciaNaoLiberada()
        {
            Publicar();
            // B5 só existe no Fluxo do front; a api (de que o front depende) tem o flag B5 desligado.
            var daApi = FlagDoAmbienteEntity.Criar(Api, "B5", false, "sub-0", T0);
            daApi.MarcarAplicado(T0);
            _flagsDoBanco.Add(daApi);
            Semear("B5", semFlag: false);

            var r = await Decidir("B5");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.dependencia-nao-liberada", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B5").And.Contain("api");
            NadaGravado();
        }

        [Fact, DisplayName("8: mesma decisão leva a api e o front: não há trava, a ordem das Ações resolve")]
        public async Task DependenciaNaMesmaDecisao()
        {
            Publicar();
            var daApi = FlagDoAmbienteEntity.Criar(Api, "B2", false, "sub-0", T0);
            daApi.MarcarAplicado(T0);
            _flagsDoBanco.Add(daApi);

            (await Decidir("B2")).IsSuccess.Should().BeTrue();
        }

        // E7.4 (critério 20): quem abriu o Fluxo (a Entrega foi aberta pela Pessoa 2) não libera, exceto o MOR, marcado como autoaprovação e com motivo.
        private const string MotivoAuto = "Sou o único responsável pela decisão hoje";

        private Task<Result> DecidirComo(bool mor, string? motivo, params string[] fatias)
            => Controle().DecidirLiberacaoAsync(_entrega, fatias, new ContextoDaLiberacao(AppId, 2, "sub-1", "Fulano", mor, motivo), Ct);

        [Fact, DisplayName("20: quem abriu o Fluxo não libera: 403 aprovacao.quem-abriu-nao-decide e nada é gravado")]
        public async Task QuemAbriuNaoLibera()
        {
            Publicar();

            var r = await DecidirComo(mor: false, motivo: MotivoAuto, "B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("aprovacao.quem-abriu-nao-decide", TipoErro.Forbidden));
            NadaGravado();
        }

        [Fact, DisplayName("20: o MOR que abriu o Fluxo libera com motivo: a Fatia fica marcada como autoaprovação, com o motivo, e a auditoria também")]
        public async Task MorAutoaprova()
        {
            Publicar();

            var r = await DecidirComo(mor: true, motivo: MotivoAuto, "B3");

            r.IsSuccess.Should().BeTrue();
            (_lib["B3"].Autoaprovacao, _lib["B3"].MotivoAutoaprovacao).Should().Be((true, MotivoAuto));
            System.Text.Json.JsonSerializer.Serialize(_auditado.Single().Depois).Should().Contain("\"autoaprovacao\":true");
        }

        [Theory, DisplayName("20: o MOR que abriu o Fluxo sem motivo (ou curto) é recusado: 422 liberacao.motivo-invalido e nada é gravado")]
        [InlineData(null)]
        [InlineData("curto")]
        public async Task MorAutoaprovaSemMotivo(string? motivo)
        {
            Publicar();

            var r = await DecidirComo(mor: true, motivo, "B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.motivo-invalido", TipoErro.Failure));
            NadaGravado();
        }

        [Fact, DisplayName("20: motivo só de espaços é recusado (10 espaços não valem 10 caracteres) e nada é gravado")]
        public async Task MotivoSoDeEspacosEhRecusado()
        {
            Publicar();

            var r = await DecidirComo(mor: true, new string(' ', 10), "B3");

            r.Errors[0].Code.Should().Be("liberacao.motivo-invalido");
            NadaGravado();
        }

        [Fact, DisplayName("20: o motivo é aparado antes de validar e de gravar")]
        public async Task MotivoEhAparado()
        {
            Publicar();

            var r = await DecidirComo(mor: true, $"   {MotivoAuto}  ", "B3");

            r.IsSuccess.Should().BeTrue();
            _lib["B3"].MotivoAutoaprovacao.Should().Be(MotivoAuto);
        }

        [Fact, DisplayName("20: quem não abriu o Fluxo libera sem motivo e sem marca de autoaprovação")]
        public async Task OutraPessoaNaoAutoaprova()
        {
            Publicar();

            (await Decidir("B3")).IsSuccess.Should().BeTrue();

            (_lib["B3"].Autoaprovacao, _lib["B3"].MotivoAutoaprovacao).Should().Be((false, null));
        }

        [Fact, DisplayName("20: Liberação sem Fatia selecionada também respeita a regra de quem abriu")]
        public async Task ListaVaziaTambemTrava()
        {
            Publicar();

            var r = await DecidirComo(mor: false, motivo: null);

            r.Errors[0].Code.Should().Be("aprovacao.quem-abriu-nao-decide");
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }
    }
}
