using System.Linq.Expressions;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Aplicacoes
{
    public sealed class ProjetoEntity : EntityBase
    {
        private ProjetoEntity() { }

        public long AplicacaoId { get; private set; }
        public long ProjetoGitLabId { get; private set; }
        public string Caminho { get; private set; } = default!;
        public string Nome { get; private set; } = default!;
        public Stack Stack { get; private set; }
        public bool Ativo { get; private set; }

        // E4 (ADR-0025): os repositórios da própria Esteira rodam com ESTEIRA_FALLBACK=true e ficam fora do esquema de Entrega/Fluxo.
        // Reconhecidos pelo último segmento do caminho; a Esteira não enxerga a variável de CI do repositório.
        public const string NomeDaApi = "esteira-api";
        public const string NomeDoFrontend = "esteira-frontend";

        // A regra, uma só vez: expressão que o EF traduz em SQL (painel X2) e que a propriedade em memória reaproveita.
        public static readonly Expression<Func<ProjetoEntity, bool>> EhDaPropriaEsteira = p =>
            p.Caminho == NomeDaApi || p.Caminho.EndsWith("/" + NomeDaApi) || p.Caminho == NomeDoFrontend || p.Caminho.EndsWith("/" + NomeDoFrontend);

        // O complemento, derivado da mesma expressão (para `Where` na consulta).
        public static readonly Expression<Func<ProjetoEntity, bool>> ForaDaPropriaEsteira =
            Expression.Lambda<Func<ProjetoEntity, bool>>(Expression.Not(EhDaPropriaEsteira.Body), EhDaPropriaEsteira.Parameters);

        private static readonly Func<ProjetoEntity, bool> DaPropriaEsteiraCompilada = EhDaPropriaEsteira.Compile();

        public bool DaPropriaEsteira => DaPropriaEsteiraCompilada(this);

        // Dados vêm do GitLab (não é digitação do usuário): valor inválido é erro de programação.
        public static ProjetoEntity Criar(long aplicacaoId, long projetoGitLabId, string caminho, string nome, Stack stack)
        {
            Guard.AgainstNullOrWhiteSpace(caminho, nameof(caminho));
            Guard.AgainstNullOrWhiteSpace(nome, nameof(nome));
            Guard.AgainstInvalidEnum<Stack>(stack, nameof(stack));

            return new ProjetoEntity
            {
                AplicacaoId = aplicacaoId,
                ProjetoGitLabId = projetoGitLabId,
                Caminho = caminho,
                Nome = nome,
                Stack = stack,
                Ativo = true
            };
        }

        public void Alterar(Stack stack, bool ativo)
        {
            Guard.AgainstInvalidEnum<Stack>(stack, nameof(stack));
            Stack = stack;
            Ativo = ativo;
        }
    }
}
