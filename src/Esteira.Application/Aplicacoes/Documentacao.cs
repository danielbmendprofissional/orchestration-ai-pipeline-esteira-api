using Esteira.Application.Common.Extensions;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Application.Aplicacoes
{
    // `Entrega:UrlDaDocumentacao`: o endereço padrão da documentação de uma API, com `{dominio}`, `{app}` e `{ambiente}`,
    // como o `Entrega:UrlDoAmbiente`. Sem ele não existe origem padrão.
    public interface IUrlDaDocumentacao
    {
        string? Modelo { get; }
    }

    public static class Documentacao
    {
        public static string NoCluster(AmbienteDeploy ambiente) => ambiente == AmbienteDeploy.Producao ? "production" : EnumKebab.Texto(ambiente);

        public static string? Padrao(IUrlDaDocumentacao? url, ProjetoEntity projeto, AmbienteDeploy ambiente)
            => projeto.Stack == Stack.Dotnet
                ? Entregas.Queries.Obter.LinkDaAplicacao.Preencher(url?.Modelo, projeto.Caminho, NoCluster(ambiente))
                : null;

        public static DocumentacaoDto Dto(IUrlDaDocumentacao? url, ProjetoEntity projeto, DocumentacaoEntity d) => new()
        {
            Id = d.PublicId,
            Ambiente = EnumKebab.Texto(d.Ambiente),
            Origem = EnumKebab.Texto(d.Origem),
            Url = d.Origem == OrigemDaDocumentacao.Outro ? d.Endereco : Padrao(url, projeto, d.Ambiente)
        };
    }
}
