using Esteira.Data.Aplicacoes.Write;
using Esteira.Data.Common.Persistence.Converters;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Esteira.Data.Fatias.Write
{
    // P2 (spec 02-review-e-aprovacao.md, "Dados"). Tipo e Estado como texto kebab-case; chave de idempotência única.
    internal sealed class AcaoBotConfiguration : IEntityTypeConfiguration<AcaoBotEntity>
    {
        public void Configure(EntityTypeBuilder<AcaoBotEntity> b)
        {
            b.ConfigurarBase("AcaoBot");
            b.Property(x => x.FatiaCodigo).IsRequired(false);
            b.Property(x => x.Ambiente).HasConversion(new EnumKebabConverter<AmbienteDeploy>());
            b.Property(x => x.Tipo).HasConversion(new EnumKebabConverter<TipoAcaoBot>());
            b.Property(x => x.Estado).HasConversion(new EnumKebabConverter<EstadoAcaoBot>());
            b.Property(x => x.ChaveIdempotencia).IsRequired();
            b.Property(x => x.Comentario).HasMaxLength(AcaoBotEntity.ComentarioMaximo);
            // E6: SHA alvo da Ação `reverter`.
            b.Property(x => x.ShaAlvo).HasMaxLength(40);
            // E3c: a Ação de MR do hotfix leva o pedido no lugar da Fatia.
            b.ToTable(t => t.HasCheckConstraint("CK_AcaoBot_FatiaOuPedido", "\"PedidoDeHotfixId\" IS NULL OR \"FatiaCodigo\" IS NULL"));
            b.HasOne<PedidoDeHotfixEntity>().WithMany().HasForeignKey(x => x.PedidoDeHotfixId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.ChaveIdempotencia).IsUnique();
            b.HasIndex(x => new { x.AplicacaoId, x.FatiaCodigo });
            b.HasOne<AplicacaoEntity>().WithMany().HasForeignKey(x => x.AplicacaoId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<PessoaEntity>().WithMany().HasForeignKey(x => x.PedidaPorPessoaId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<AcaoBotEntity>().WithMany().HasForeignKey(x => x.DependeDeAcaoId).OnDelete(DeleteBehavior.Restrict);
            // P2b: a Ação que esta repete (Reexecutar); opcional, Restrict como a dependência.
            b.HasOne<AcaoBotEntity>().WithMany().HasForeignKey(x => x.ReexecucaoDeAcaoId).OnDelete(DeleteBehavior.Restrict);
            // E4: Ações do Fluxo apontam para o Fluxo; Restrict como as demais.
            b.HasOne<FluxoEntity>().WithMany().HasForeignKey(x => x.FluxoId).OnDelete(DeleteBehavior.Restrict);
        }
    }
}
