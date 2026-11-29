using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Aplicacoes
{
    public sealed class PapelAplicacaoEntity : EntityBase
    {
        // A1b: limite de tamanho (também HasMaxLength na coluna).
        public const int MaxUsuario = 100;

        private PapelAplicacaoEntity() { }

        public long AplicacaoId { get; private set; }
        // `sub` do Keycloak.
        public string Usuario { get; private set; } = default!;
        public PapelAplicacao Papel { get; private set; }

        public static PapelAplicacaoEntity Criar(long aplicacaoId, string usuario, PapelAplicacao papel)
        {
            Guard.AgainstNullOrWhiteSpace(usuario, nameof(usuario));
            Guard.AgainstInvalidEnum<PapelAplicacao>(papel, nameof(papel));
            // Entrada de usuário passa antes pelo validator (papel.usuario-grande, 422); aqui é só a rede de segurança.
            if (usuario.Length > MaxUsuario)
                throw new ArgumentException($"usuario aceita até {MaxUsuario} caracteres", nameof(usuario));

            return new PapelAplicacaoEntity { AplicacaoId = aplicacaoId, Usuario = usuario, Papel = papel };
        }
    }
}
