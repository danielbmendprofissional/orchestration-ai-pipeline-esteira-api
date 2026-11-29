using Esteira.Data.Aplicacoes.Write;
using Esteira.Data.Common.Persistence.Converters;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Excecoes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Esteira.Data.Excecoes.Write
{
    // E2b (spec 04-excecoes.md, "Dados"). Valem também no contexto de leitura (mesma tabela).
    internal sealed class ExcecaoConfiguration : IEntityTypeConfiguration<ExcecaoEntity>
    {
        public void Configure(EntityTypeBuilder<ExcecaoEntity> b)
        {
            b.ConfigurarBase("Excecao");
            b.Property(x => x.ChaveDoTipo).HasMaxLength(ExcecaoEntity.MaxChave).IsRequired();
            b.Property(x => x.AchadoTitulo).HasMaxLength(ExcecaoEntity.MaxTitulo).IsRequired();
            b.Property(x => x.AchadoFonte).HasMaxLength(ExcecaoEntity.MaxFonte).IsRequired();
            b.Property(x => x.AchadoRegraId).HasMaxLength(ExcecaoEntity.MaxRegraId);
            b.Property(x => x.AchadoSeveridade).HasConversion(new EnumKebabConverter<SeveridadeAchado>());
            b.Property(x => x.Tipo).HasConversion(new EnumKebabConverter<TipoExcecao>());
            b.Property(x => x.Estado).HasConversion(new EnumKebabConverter<EstadoExcecao>());
            b.Property(x => x.Origem).HasConversion(new EnumKebabConverter<OrigemExcecao>());
            b.Property(x => x.Motivo).HasMaxLength(ExcecaoEntity.MaxMotivo).IsRequired();
            b.Property(x => x.MotivoDaDecisao).HasMaxLength(ExcecaoEntity.MaxMotivoDaDecisao);
            b.Property(x => x.PedidaPorSub).HasMaxLength(ExcecaoEntity.MaxSub).IsRequired();
            b.Property(x => x.PedidaPorNome).HasMaxLength(ExcecaoEntity.MaxNome).IsRequired();
            b.Property(x => x.DecididaPorSub).HasMaxLength(ExcecaoEntity.MaxSub);
            b.Property(x => x.DecididaPorNome).HasMaxLength(ExcecaoEntity.MaxNome);
            b.Property(x => x.OrdenadaPor).HasMaxLength(ExcecaoEntity.MaxOrdenadaPor);

            // Ambientes (qa, hml, producao): lista em texto kebab separado por vírgula, pelo campo privado.
            b.Ignore(x => x.Ambientes);
            b.Property<List<AmbienteDeploy>>("_ambientes")
                .HasColumnName("Ambientes")
                .IsRequired()
                .HasMaxLength(40)
                .HasConversion(
                    v => string.Join(',', v.Select(EnumKebabConverter<AmbienteDeploy>.Texto)),
                    v => v.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(EnumKebabConverter<AmbienteDeploy>.Valor).ToList(),
                    new ValueComparer<List<AmbienteDeploy>>(
                        (a, c) => a != null && c != null && a.SequenceEqual(c),
                        v => v.Aggregate(0, (h, i) => HashCode.Combine(h, i)),
                        v => v.ToList()));

            // Concorrência otimista (ADR-0009): a coluna de sistema xmin do PostgreSQL (o token "Versao" da spec),
            // o mesmo padrão do Fluxo e da Etapa. Duas decisões simultâneas: uma vence, a outra recebe a exceção de concorrência.
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();

            // Só um pedido pendente por tipo de Achado na Aplicação; várias ativas do mesmo tipo convivem.
            b.HasIndex(x => new { x.AplicacaoId, x.ChaveDoTipo }).IsUnique().HasFilter("\"Estado\" = 'pendente'");
            b.HasIndex(x => new { x.AplicacaoId, x.Estado });
            b.HasIndex(x => x.RenovaId);

            b.HasOne<AplicacaoEntity>().WithMany().HasForeignKey(x => x.AplicacaoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<ExcecaoEntity>().WithMany().HasForeignKey(x => x.RenovaId).OnDelete(DeleteBehavior.Restrict);
        }
    }
}
