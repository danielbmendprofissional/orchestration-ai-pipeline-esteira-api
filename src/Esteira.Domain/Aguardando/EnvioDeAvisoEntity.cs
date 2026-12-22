using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Aguardando
{
    // Persistido em kebab: enviado, sem-email, falhou.
    public enum ResultadoDeEnvioDeAviso { Enviado, SemEmail, Falhou }

    // E3b: o aviso por e-mail de uma Decisão para uma pessoa. Único por pessoa (`sub`) + id do item: é o que impede repetir o e-mail,
    // inclusive entre réplicas do job (o índice único decide a corrida). Não guarda corpo nem endereço.
    public sealed class EnvioDeAvisoEntity : EntityBase
    {
        public const int ItemIdMaximo = 300;
        public const int TipoMaximo = 60;

        private EnvioDeAvisoEntity() { }

        public string Sub { get; private set; } = default!;
        public string ItemId { get; private set; } = default!;
        public string Tipo { get; private set; } = default!;
        public Guid AplicacaoPublicId { get; private set; }
        public DateTime EnviadoEm { get; private set; }
        public ResultadoDeEnvioDeAviso Resultado { get; private set; }
        public int Tentativas { get; private set; }

        public static EnvioDeAvisoEntity Reservar(string sub, string itemId, string tipo, Guid aplicacaoPublicId, ResultadoDeEnvioDeAviso inicial, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));
            Guard.AgainstNullOrWhiteSpace(itemId, nameof(itemId));
            Guard.AgainstNullOrWhiteSpace(tipo, nameof(tipo));

            return new EnvioDeAvisoEntity
            {
                Sub = sub,
                ItemId = itemId.Length > ItemIdMaximo ? itemId[..ItemIdMaximo] : itemId,
                Tipo = tipo.Length > TipoMaximo ? tipo[..TipoMaximo] : tipo,
                AplicacaoPublicId = aplicacaoPublicId,
                EnviadoEm = em,
                Resultado = inicial,
                Tentativas = 1
            };
        }
    }
}
