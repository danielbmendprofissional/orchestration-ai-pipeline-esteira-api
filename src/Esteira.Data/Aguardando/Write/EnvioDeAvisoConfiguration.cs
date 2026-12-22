using Esteira.Data.Aplicacoes.Write;
using Esteira.Data.Common.Persistence.Converters;
using Esteira.Domain.Aguardando;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Esteira.Data.Aguardando.Write
{
    // E3b (spec 17, "Dados"): envio de aviso, único por pessoa + id do item (ADR-0009: a invariante vira índice único).
    internal sealed class EnvioDeAvisoConfiguration : IEntityTypeConfiguration<EnvioDeAvisoEntity>
    {
        public void Configure(EntityTypeBuilder<EnvioDeAvisoEntity> b)
        {
            b.ConfigurarBase("EnvioDeAviso");
            b.Property(x => x.Sub).IsRequired().HasMaxLength(200);
            b.Property(x => x.ItemId).IsRequired().HasMaxLength(EnvioDeAvisoEntity.ItemIdMaximo);
            b.Property(x => x.Tipo).IsRequired().HasMaxLength(EnvioDeAvisoEntity.TipoMaximo);
            b.Property(x => x.Resultado).HasConversion(new EnumKebabConverter<ResultadoDeEnvioDeAviso>());
            b.HasIndex(x => new { x.Sub, x.ItemId }).IsUnique();
        }
    }
}
