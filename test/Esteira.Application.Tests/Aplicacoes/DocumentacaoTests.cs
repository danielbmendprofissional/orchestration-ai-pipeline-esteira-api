using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Aplicacoes.Commands.Documentacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Aplicacoes
{
    // Aba Documentação: uma por Projeto e Ambiente; endereço padrão (só API) ou outro.
    public class DocumentacaoTests : CadastroTestBase
    {
        private sealed record Url(string? Modelo) : IUrlDaDocumentacao;

        private static readonly Url Configurada = new("https://{dominio}-{ambiente}.localhost:8444/api/scalar/");

        private readonly AmbienteProjetoEntity _qa;

        public DocumentacaoTests()
        {
            Projeto.GetType().GetProperty(nameof(ProjetoEntity.Caminho))!.SetValue(Projeto, "g/valuto/valuto-api");
            _qa = AmbienteProjetoEntity.Criar(Projeto.Id, AmbienteDeploy.Qa).Value;
            Projetos.ObterAmbienteAsync(Projeto.Id, AmbienteDeploy.Qa, Arg.Any<CancellationToken>()).Returns(_qa);
        }

        private Task<Result<DocumentacaoDto>> Criar(string origem, string? endereco = null, IUrlDaDocumentacao? url = null, string ambiente = "qa")
            => new CriarDocumentacaoHandler(Autorizacao, Projetos, Uow, Auditoria, url)
                .Handle(new CriarDocumentacaoCommand(Projeto.PublicId, ambiente, origem, endereco), Ct);

        [Fact, DisplayName("Origem padrão de uma API: o endereço sai da configuração e nada é gravado no endereço")]
        public async Task Padrao()
        {
            var r = await Criar("padrao", "https://ignorado", Configurada);

            r.Value.Url.Should().Be("https://valuto-qa.localhost:8444/api/scalar/");
            await Projetos.Received(1).AdicionarDocumentacaoAsync(Arg.Is<DocumentacaoEntity>(d => d.Endereco == null), Arg.Any<CancellationToken>());
            Auditoria.Received(1).Registrar("Documentacao", Arg.Any<Guid>(), AcaoAuditoria.Criou, Arg.Is<object?>(o => o == null), Arg.Is<object?>(o => o != null), Arg.Any<DadosDoRegistro>());
        }

        [Fact, DisplayName("Outro endereço: fica o informado, sem espaços nas pontas")]
        public async Task Outro()
        {
            var r = await Criar("outro", "  https://wiki.exemplo.com/api  ");

            r.Value.Url.Should().Be("https://wiki.exemplo.com/api");
            r.Value.Origem.Should().Be("outro");
        }

        [Theory, DisplayName("Endereço sem https, com usuário e senha ou vazio é recusado")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("http://wiki.exemplo.com")]
        [InlineData("wiki.exemplo.com")]
        [InlineData("https://usuario:senha@wiki.exemplo.com")] // betterleaks:allow
        public async Task EnderecoInvalido(string? endereco)
        {
            var r = await Criar("outro", endereco);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("documentacao.endereco-invalido");
        }

        [Fact, DisplayName("Padrão sem configuração ou em Projeto de front é recusado")]
        public async Task SemPadrao()
        {
            (await Criar("padrao")).Errors.Should().ContainSingle().Which.Code.Should().Be("documentacao.sem-padrao");
            var front = DefinirId(ProjetoEntity.Criar(AplicacaoId, 5, "valuto/front", "front", Stack.Angular), 10);
            DocumentacaoEntity.Criar(front.Id, front.Stack, AmbienteDeploy.Qa, OrigemDaDocumentacao.Padrao, null)
                .Errors.Should().ContainSingle().Which.Code.Should().Be("documentacao.padrao-so-api");
        }

        [Fact, DisplayName("Uma por Projeto e Ambiente")]
        public async Task Duplicada()
        {
            Projetos.DocumentacaoExisteAsync(Projeto.Id, AmbienteDeploy.Qa, Arg.Any<CancellationToken>()).Returns(true);

            var r = await Criar("outro", "https://wiki.exemplo.com");

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("documentacao.duplicada");
        }

        [Fact, DisplayName("Ambiente desabilitado não recebe documentação")]
        public async Task Desabilitado()
        {
            var hml = AmbienteProjetoEntity.Criar(Projeto.Id, AmbienteDeploy.Hml).Value;
            hml.Alterar(false);
            Projetos.ObterAmbienteAsync(Projeto.Id, AmbienteDeploy.Hml, Arg.Any<CancellationToken>()).Returns(hml);

            var r = await Criar("outro", "https://wiki.exemplo.com", ambiente: "hml");

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("ambiente.desabilitado");
        }

        [Fact, DisplayName("Sem permissão de editar o cadastro: nada é gravado")]
        public async Task SemPermissao()
        {
            NegarAutorizacao(new Erro("aplicacao.sem-permissao", "x", TipoErro.Forbidden));

            var r = await Criar("outro", "https://wiki.exemplo.com");

            r.IsSuccess.Should().BeFalse();
            await Projetos.DidNotReceiveWithAnyArgs().AdicionarDocumentacaoAsync(default!, Ct);
        }

        [Fact, DisplayName("Altera e exclui, auditando; a que não existe responde nao-encontrada")]
        public async Task AlteraEExclui()
        {
            var d = DocumentacaoEntity.Criar(Projeto.Id, Stack.Dotnet, AmbienteDeploy.Qa, OrigemDaDocumentacao.Outro, "https://a.exemplo.com").Value;
            Projetos.ObterDocumentacaoAsync(Projeto.Id, d.PublicId, Arg.Any<CancellationToken>()).Returns(d);

            var alterada = await new AlterarDocumentacaoHandler(Autorizacao, Projetos, Uow, Auditoria)
                .Handle(new AlterarDocumentacaoCommand(Projeto.PublicId, d.PublicId, "outro", "https://b.exemplo.com"), Ct);
            var removida = await new RemoverDocumentacaoHandler(Autorizacao, Projetos, Auditoria)
                .Handle(new RemoverDocumentacaoCommand(Projeto.PublicId, d.PublicId), Ct);
            var outra = await new RemoverDocumentacaoHandler(Autorizacao, Projetos, Auditoria)
                .Handle(new RemoverDocumentacaoCommand(Projeto.PublicId, Guid.NewGuid()), Ct);

            alterada.Value.Url.Should().Be("https://b.exemplo.com");
            removida.IsSuccess.Should().BeTrue();
            Projetos.Received(1).RemoverDocumentacao(d);
            outra.Errors.Should().ContainSingle().Which.Code.Should().Be("documentacao.nao-encontrada");
            Auditoria.Received(1).Registrar("Documentacao", d.PublicId, AcaoAuditoria.Removeu, Arg.Is<object?>(o => o != null), Arg.Is<object?>(o => o == null), Arg.Any<DadosDoRegistro>());
        }
    }
}
