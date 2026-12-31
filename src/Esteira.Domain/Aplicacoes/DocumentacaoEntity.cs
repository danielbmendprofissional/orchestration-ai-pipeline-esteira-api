using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Aplicacoes
{
    // Padrao: o endereço montado pela configuração da Esteira (só API). Outro: o que a pessoa informar.
    public enum OrigemDaDocumentacao { Padrao, Outro }

    // Onde está a documentação de um Projeto em um Ambiente. Uma por Projeto e Ambiente.
    public sealed class DocumentacaoEntity : EntityBase
    {
        public const int MaxEndereco = 512;

        private DocumentacaoEntity() { }

        public long ProjetoId { get; private set; }
        public AmbienteDeploy Ambiente { get; private set; }
        public OrigemDaDocumentacao Origem { get; private set; }
        // Só na origem Outro; na Padrao o endereço sai da configuração a cada leitura.
        public string? Endereco { get; private set; }

        public static Result<DocumentacaoEntity> Criar(long projetoId, Stack stack, AmbienteDeploy ambiente, OrigemDaDocumentacao origem, string? endereco)
        {
            Guard.AgainstInvalidEnum<AmbienteDeploy>(ambiente, nameof(ambiente));

            var documentacao = new DocumentacaoEntity { ProjetoId = projetoId, Ambiente = ambiente };
            var alterada = documentacao.Alterar(stack, origem, endereco);
            return alterada.IsSuccess ? Result<DocumentacaoEntity>.Sucesso(documentacao) : Result<DocumentacaoEntity>.Falha(alterada.Errors.ToArray());
        }

        public Result Alterar(Stack stack, OrigemDaDocumentacao origem, string? endereco)
        {
            Guard.AgainstInvalidEnum<OrigemDaDocumentacao>(origem, nameof(origem));

            if (origem == OrigemDaDocumentacao.Padrao)
            {
                if (stack != Stack.Dotnet)
                    return Result.Falha(new Erro("documentacao.padrao-so-api", "O endereço padrão só existe para Projeto de API. Informe o endereço.", TipoErro.Validation));
                Origem = origem;
                Endereco = null;
                return Result.Sucesso();
            }

            var valor = (endereco ?? string.Empty).Trim();
            // Sem usuário e senha no endereço: a Esteira não guarda segredo, e o link fica visível para todos da Aplicação.
            if (valor.Length is 0 or > MaxEndereco
                || !Uri.TryCreate(valor, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
            {
                return Result.Falha(new Erro("documentacao.endereco-invalido",
                    $"Informe um endereço que comece com https://, sem usuário e senha, com até {MaxEndereco} caracteres.", TipoErro.Validation));
            }

            Origem = origem;
            Endereco = valor;
            return Result.Sucesso();
        }
    }
}
