using Esteira.Data.Aplicacoes.Write;
using Esteira.Data.Common.Persistence.Converters;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Esteira.Data.Entregas.Write
{
    // E1 (spec 01-entrega-e-fluxo.md, "Dados"). Valem também no contexto de leitura (mesmas tabelas).
    internal sealed class EntregaConfiguration : IEntityTypeConfiguration<EntregaEntity>
    {
        public void Configure(EntityTypeBuilder<EntregaEntity> b)
        {
            b.ConfigurarBase("Entrega");
            b.Property(x => x.Situacao).HasConversion(new EnumKebabConverter<SituacaoEntrega>());
            // E7: Liberação decidida uma vez por Entrega publicada.
            // E1a: nome da Entrega (1-80, validado na Abertura); nulo nas antigas (expand-only).
            b.Property(x => x.Nome).HasMaxLength(80);
            b.Property(x => x.LiberacaoDecididaEm);
            b.Property(x => x.LiberacaoDecididaPorSub).HasMaxLength(200);
            // E4: xmin como token de concorrência da Entrega (ADR-0009): quem supera Fluxos dela a toca (IEntregaRepositorio.Tocar) e a
            // segunda transação conflita. Coluna de sistema: sem DDL.
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            // E3c: hotfix. O índice é a invariante "no máximo uma Entrega não cancelada e não superada por pedido" (ADR-0009).
            b.Property(x => x.Tipo).HasConversion(new EnumKebabConverter<TipoEntrega>()).HasDefaultValue(TipoEntrega.Normal);
            b.Property(x => x.SuperadaEm);
            b.HasIndex(x => x.PedidoDeHotfixId).IsUnique()
                .HasFilter("\"PedidoDeHotfixId\" IS NOT NULL AND \"Situacao\" <> 'cancelada' AND \"SuperadaEm\" IS NULL");
            b.ToTable(t => t.HasCheckConstraint("CK_Entrega_HotfixComPedido", "(\"Tipo\" = 'hotfix') = (\"PedidoDeHotfixId\" IS NOT NULL)"));
            b.HasOne<PedidoDeHotfixEntity>().WithMany().HasForeignKey(x => x.PedidoDeHotfixId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.AplicacaoId, x.Situacao });
            b.HasOne<AplicacaoEntity>().WithMany().HasForeignKey(x => x.AplicacaoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<PessoaEntity>().WithMany().HasForeignKey(x => x.AbertaPorPessoaId).OnDelete(DeleteBehavior.Restrict);
            b.HasMany(x => x.Fluxos).WithOne().HasForeignKey(f => f.EntregaId).OnDelete(DeleteBehavior.Cascade);
            b.Navigation(x => x.Fluxos).UsePropertyAccessMode(PropertyAccessMode.Field);
        }
    }

    internal sealed class FluxoConfiguration : IEntityTypeConfiguration<FluxoEntity>
    {
        public void Configure(EntityTypeBuilder<FluxoEntity> b)
        {
            b.ConfigurarBase("Fluxo");
            b.Property(x => x.TipoMudanca).HasConversion(new EnumKebabConverter<TipoMudanca>());
            b.Property(x => x.Sha).HasMaxLength(40);
            b.Property(x => x.Versao);
            // E4b: número X.Y.Z sem repetição no Projeto (defesa final); filtrado porque o Fluxo só ganha número ao reservar a produção.
            // O índice filtrado não cobre Fluxo sem número: o de ProjetoId (FK) fica explícito para o EF não o descartar como prefixo.
            b.HasIndex(x => x.ProjetoId);
            b.HasIndex(x => new { x.ProjetoId, x.Versao }).IsUnique().HasFilter("\"Versao\" IS NOT NULL");
            // E4b: rótulo (job `rotulo`); estado calculado, nunca gravado.
            b.Property(x => x.RotuladoEm);
            b.Property(x => x.RotuloFalhouEm);
            b.Property(x => x.TentativasDeRotulo).HasDefaultValue(0);
            // E5: nulo = Notas ainda não geradas.
            b.Property(x => x.NotasGeradasEm);
            // E4: Superado; nunca volta. SuperadoPorFluxoId sem FK de propósito (o Fluxo que superou pode ser apagado com a Entrega dele).
            b.Property(x => x.SuperadoEm);
            b.Property(x => x.SuperadoPorFluxoId);
            // E6: Cancelamento (os cinco campos juntos e uma vez) e reversão; RevertidoPorRollbackId/DesvinculadaDeEntregaId sem FK de propósito (rastro, como o Superado).
            b.Property(x => x.CanceladoEm);
            b.Property(x => x.CanceladoPorSub).HasMaxLength(200);
            b.Property(x => x.CanceladoPorNome).HasMaxLength(200);
            b.Property(x => x.MotivoCancelamento).HasMaxLength(FluxoEntity.MotivoMaximo);
            b.Property(x => x.DestinoDoCodigo).HasConversion(new EnumKebabConverter<DestinoDoCodigo>());
            b.Property(x => x.RevertidoEm);
            b.Property(x => x.RevertidoPorRollbackId);
            b.Property(x => x.DesvinculadaDeEntregaId);
            // Concorrência otimista (ADR-0009): a coluna de sistema xmin do PostgreSQL, sem coluna própria.
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            b.HasIndex(x => new { x.EntregaId, x.ProjetoId }).IsUnique();
            b.ToTable(t => t.HasCheckConstraint("CK_Fluxo_ShaHex", "\"Sha\" IS NULL OR \"Sha\" ~ '^[0-9a-f]{40}$'"));
            // E6: os cinco campos do Cancelamento vêm juntos (todos ou nenhum) e o destino é reverter ou absorver.
            b.ToTable(t => t.HasCheckConstraint("CK_Fluxo_CancelamentoCompleto",
                "(\"CanceladoEm\" IS NULL AND \"CanceladoPorSub\" IS NULL AND \"CanceladoPorNome\" IS NULL AND \"MotivoCancelamento\" IS NULL AND \"DestinoDoCodigo\" IS NULL) "
                + "OR (\"CanceladoEm\" IS NOT NULL AND \"CanceladoPorSub\" IS NOT NULL AND \"CanceladoPorNome\" IS NOT NULL AND \"MotivoCancelamento\" IS NOT NULL AND \"DestinoDoCodigo\" IN ('reverter', 'absorver'))"));
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
            b.HasMany(x => x.Fatias).WithOne().HasForeignKey(f => f.FluxoId).OnDelete(DeleteBehavior.Cascade);
            b.Navigation(x => x.Fatias).UsePropertyAccessMode(PropertyAccessMode.Field);
            b.HasMany(x => x.Etapas).WithOne().HasForeignKey(e => e.FluxoId).OnDelete(DeleteBehavior.Cascade);
            b.Navigation(x => x.Etapas).UsePropertyAccessMode(PropertyAccessMode.Field);
        }
    }

    // E1b (spec 02-tela-da-entrega.md, "Dados"): uma linha por Fluxo e Etapa.
    internal sealed class EtapaFluxoConfiguration : IEntityTypeConfiguration<EtapaFluxoEntity>
    {
        public void Configure(EntityTypeBuilder<EtapaFluxoEntity> b)
        {
            b.ConfigurarBase("EtapaFluxo");
            b.Property(x => x.Etapa).HasConversion(new EnumKebabConverter<EtapaDoFluxo>());
            b.Property(x => x.Estado).HasConversion(new EnumKebabConverter<EstadoEtapa>());
            b.Property(x => x.CodigoFalha);
            b.Property(x => x.PuladaPor).HasMaxLength(200);
            b.Property(x => x.PuladaMotivo).HasMaxLength(1000);
            b.Property(x => x.DecididaPorSub).HasMaxLength(200);
            b.Property(x => x.DecididaPorNome).HasMaxLength(200);
            b.Property(x => x.MotivoDaDecisao).HasMaxLength(2000);
            b.Property(x => x.Autoaprovacao).HasDefaultValue(false);
            b.Property(x => x.TentativasDeDisparo).HasDefaultValue(0);
            // Concorrência otimista: esteira-abrir e webhook podem gravar a mesma Etapa juntos.
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            b.HasIndex(x => new { x.FluxoId, x.Etapa }).IsUnique();
        }
    }

    internal sealed class FluxoFatiaConfiguration : IEntityTypeConfiguration<FluxoFatiaEntity>
    {
        public void Configure(EntityTypeBuilder<FluxoFatiaEntity> b)
        {
            b.ConfigurarBase("FluxoFatia");
            b.Property(x => x.CodigoFatia).IsRequired();
            // E6: nasce false; a Abertura grava true quando a spec da Fatia declara `contract: sim`.
            b.Property(x => x.ComContract).HasDefaultValue(false);
            b.HasIndex(x => new { x.FluxoId, x.CodigoFatia }).IsUnique();
        }
    }

    internal sealed class OcupacaoAmbienteConfiguration : IEntityTypeConfiguration<OcupacaoAmbienteEntity>
    {
        public void Configure(EntityTypeBuilder<OcupacaoAmbienteEntity> b)
        {
            b.ConfigurarBase("OcupacaoAmbiente");
            b.Property(x => x.Ambiente).HasConversion(new EnumKebabConverter<AmbienteDeploy>());
            // A invariante é do banco, não de consulta antes de gravar (ADR-0009). qa não tem ocupação.
            b.HasIndex(x => new { x.ProjetoId, x.Ambiente }).IsUnique();
            b.ToTable(t => t.HasCheckConstraint("CK_OcupacaoAmbiente_SoHmlEProducao", "\"Ambiente\" IN ('hml', 'producao')"));
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<FluxoEntity>().WithMany().HasForeignKey(x => x.FluxoId).OnDelete(DeleteBehavior.Restrict);
        }
    }
}

namespace Esteira.Data.Entregas.Write
{
    // E4 (spec 06-orquestracao-do-fluxo.md, "Dados"): fila FIFO por Projeto×Ambiente; um Fluxo entra uma vez por Ambiente.
    internal sealed class FilaAmbienteConfiguration : IEntityTypeConfiguration<FilaAmbienteEntity>
    {
        public void Configure(EntityTypeBuilder<FilaAmbienteEntity> b)
        {
            b.ConfigurarBase("FilaAmbiente");
            b.Property(x => x.Ambiente).HasConversion(new EnumKebabConverter<AmbienteDeploy>());
            b.HasIndex(x => new { x.FluxoId, x.Ambiente }).IsUnique();
            b.HasIndex(x => new { x.ProjetoId, x.Ambiente, x.EntrouEm, x.Id });
            b.ToTable(t => t.HasCheckConstraint("CK_FilaAmbiente_SoHmlEProducao", "\"Ambiente\" IN ('hml', 'producao')"));
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<FluxoEntity>().WithMany().HasForeignKey(x => x.FluxoId).OnDelete(DeleteBehavior.Cascade);
        }
    }

    // E4: uma linha por Etapa×Destino.
    internal sealed class DeployConfiguration : IEntityTypeConfiguration<DeployEntity>
    {
        public void Configure(EntityTypeBuilder<DeployEntity> b)
        {
            b.ConfigurarBase("Deploy");
            b.Property(x => x.Destino).IsRequired().HasMaxLength(200);
            b.Property(x => x.Estado).HasConversion(new EnumKebabConverter<EstadoDeploy>());
            b.HasIndex(x => new { x.EtapaFluxoId, x.Destino }).IsUnique();
            b.HasOne<EtapaFluxoEntity>().WithMany().HasForeignKey(x => x.EtapaFluxoId).OnDelete(DeleteBehavior.Cascade);
        }
    }
}

namespace Esteira.Data.Entregas.Write
{
    // E5 (spec 08-notas-de-entrega.md, "Dados"). Versao é o token de concorrência (edição × edição, edição × regeneração);
    // o índice único FluxoId+CodigoFatia é a defesa final contra duas gerações simultâneas.
    internal sealed class NotaDeEntregaConfiguration : IEntityTypeConfiguration<NotaDeEntregaEntity>
    {
        public void Configure(EntityTypeBuilder<NotaDeEntregaEntity> b)
        {
            b.ConfigurarBase("NotaDeEntrega");
            b.Property(x => x.CodigoFatia).IsRequired();
            b.Property(x => x.Titulo).IsRequired().HasMaxLength(NotaDeEntregaEntity.LimiteDoTitulo);
            b.Property(x => x.Texto).IsRequired().HasMaxLength(NotaDeEntregaEntity.LimiteDoTexto);
            b.Property(x => x.Origem).HasConversion(new EnumKebabConverter<OrigemDaNota>());
            b.Property(x => x.EditadaPorSub).HasMaxLength(200);
            b.Property(x => x.EditadaPorNome).HasMaxLength(200);
            b.Property(x => x.Versao).IsConcurrencyToken();
            // E7: nulo = Nota ainda editável.
            b.Property(x => x.TravadaEm);
            b.HasIndex(x => new { x.FluxoId, x.CodigoFatia }).IsUnique();
            b.HasOne<FluxoEntity>().WithMany().HasForeignKey(x => x.FluxoId).OnDelete(DeleteBehavior.Cascade);
        }
    }

    // X4 (spec 19-backups-pre-publicacao.md, "Dados"): um backup por Fluxo.
    internal sealed class BackupPrePublicacaoConfiguration : IEntityTypeConfiguration<BackupPrePublicacaoEntity>
    {
        public void Configure(EntityTypeBuilder<BackupPrePublicacaoEntity> b)
        {
            b.ConfigurarBase("BackupPrePublicacao");
            b.Property(x => x.Nome).IsRequired().HasMaxLength(BackupPrePublicacaoEntity.MaxNome);
            b.Property(x => x.Local).IsRequired().HasMaxLength(BackupPrePublicacaoEntity.MaxLocal);
            b.HasIndex(x => x.FluxoId).IsUnique();
            b.HasOne<FluxoEntity>().WithMany().HasForeignKey(x => x.FluxoId).OnDelete(DeleteBehavior.Cascade);
        }
    }

    internal sealed class InsumoDasNotasConfiguration : IEntityTypeConfiguration<InsumoDasNotasEntity>
    {
        private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

        private static Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<IReadOnlyList<T>> Jsonb<T>(
            Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<IReadOnlyList<T>> p)
        {
            var comparer = new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<IReadOnlyList<T>>(
                (a, c) => a != null && c != null && a.SequenceEqual(c),
                v => v.Aggregate(0, (h, i) => HashCode.Combine(h, i)),
                v => v.ToList());
            return p.HasConversion(
                    v => System.Text.Json.JsonSerializer.Serialize(v, Json),
                    v => (IReadOnlyList<T>)(System.Text.Json.JsonSerializer.Deserialize<List<T>>(v, Json) ?? new List<T>()),
                    comparer)
                .HasColumnType("jsonb")
                .IsRequired();
        }

        public void Configure(EntityTypeBuilder<InsumoDasNotasEntity> b)
        {
            b.ConfigurarBase("InsumoDasNotas");
            Jsonb(b.Property(x => x.Endpoints));
            Jsonb(b.Property(x => x.Rotas));
            Jsonb(b.Property(x => x.Screenshots));
            b.HasIndex(x => x.FluxoId).IsUnique();
            b.HasOne<FluxoEntity>().WithMany().HasForeignKey(x => x.FluxoId).OnDelete(DeleteBehavior.Cascade);
        }
    }
}

namespace Esteira.Data.Entregas.Write
{
    // E7 (spec 09-liberacao-e-flags.md, "Dados"). O estado do flag de produção mora no banco; xmin é o token de concorrência
    // (dois comandos sobre o mesmo flag aceitam um e recusam o outro).
    internal sealed class FlagDoAmbienteConfiguration : IEntityTypeConfiguration<FlagDoAmbienteEntity>
    {
        public void Configure(EntityTypeBuilder<FlagDoAmbienteEntity> b)
        {
            b.ConfigurarBase("FlagDoAmbiente");
            b.Property(x => x.Ambiente).HasConversion(new EnumKebabConverter<AmbienteDeploy>());
            b.Property(x => x.CodigoFatia).IsRequired();
            b.Property(x => x.Estado).HasConversion(new EnumKebabConverter<EstadoDoFlag>());
            b.Property(x => x.AtualizadoPorSub).HasMaxLength(200);
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            b.HasIndex(x => new { x.ProjetoId, x.Ambiente, x.CodigoFatia }).IsUnique();
            b.ToTable(t => t.HasCheckConstraint("CK_FlagDoAmbiente_SoProducao", "\"Ambiente\" = 'producao'"));
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
        }
    }

    // E7: uma linha por Aplicação e Fatia; a unicidade é a defesa final contra duas criações simultâneas (reentrega do webhook).
    internal sealed class LiberacaoDaFatiaConfiguration : IEntityTypeConfiguration<LiberacaoDaFatiaEntity>
    {
        public void Configure(EntityTypeBuilder<LiberacaoDaFatiaEntity> b)
        {
            b.ConfigurarBase("LiberacaoDaFatia");
            b.Property(x => x.CodigoFatia).IsRequired();
            b.Property(x => x.Estado).HasConversion(new EnumKebabConverter<EstadoLiberacao>());
            b.Property(x => x.DecididaPorSub).HasMaxLength(200);
            b.Property(x => x.DecididaPorNome).HasMaxLength(200);
            b.Property(x => x.MotivoAutoaprovacao).HasMaxLength(2000);
            b.Property(x => x.Autoaprovacao).HasDefaultValue(false);
            b.Property(x => x.CriadaEm).HasDefaultValueSql("now()");
            b.Property(x => x.LiberadaDepois).HasDefaultValue(false);
            b.Property(x => x.ExcluidaPorSub).HasMaxLength(200);
            b.Property(x => x.ExcluidaPorNome).HasMaxLength(200);
            b.Property(x => x.MotivoExclusao).HasMaxLength(2000);
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            b.HasIndex(x => new { x.AplicacaoId, x.CodigoFatia }).IsUnique();
            b.HasIndex(x => x.EntregaId);
            b.HasOne<AplicacaoEntity>().WithMany().HasForeignKey(x => x.AplicacaoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<EntregaEntity>().WithMany().HasForeignKey(x => x.EntregaId).OnDelete(DeleteBehavior.Restrict);
        }
    }

    // E8: uma linha por Aplicação e Fatia excluída enquanto Pronta; nunca desfeita. A unicidade é a defesa final contra duas exclusões simultâneas.
    internal sealed class FatiaExcluidaConfiguration : IEntityTypeConfiguration<FatiaExcluidaEntity>
    {
        public void Configure(EntityTypeBuilder<FatiaExcluidaEntity> b)
        {
            b.ConfigurarBase("FatiaExcluida");
            b.Property(x => x.CodigoFatia).IsRequired();
            b.Property(x => x.ExcluidaPorSub).IsRequired().HasMaxLength(200);
            b.Property(x => x.ExcluidaPorNome).IsRequired().HasMaxLength(200);
            b.Property(x => x.MotivoExclusao).IsRequired().HasMaxLength(2000);
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            b.HasIndex(x => new { x.AplicacaoId, x.CodigoFatia }).IsUnique();
            b.HasOne<AplicacaoEntity>().WithMany().HasForeignKey(x => x.AplicacaoId).OnDelete(DeleteBehavior.Restrict);
        }
    }

    // Uma resposta por MR e commit em produção: o índice é a defesa contra duas telas gravando ao mesmo tempo.
    internal sealed class ContencaoEmProducaoConfiguration : IEntityTypeConfiguration<ContencaoEmProducaoEntity>
    {
        public void Configure(EntityTypeBuilder<ContencaoEmProducaoEntity> b)
        {
            b.ConfigurarBase("ContencaoEmProducao");
            b.Property(x => x.ShaEmProducao).IsRequired().HasMaxLength(64);
            b.HasIndex(x => new { x.ShaEmProducao, x.ProjetoGitLabId, x.MrIid }).IsUnique();
        }
    }

    // E7: no máximo uma divergência aberta (ResolvidaEm nulo) por Projeto, Ambiente e Fatia.
    internal sealed class DivergenciaDeFlagConfiguration : IEntityTypeConfiguration<DivergenciaDeFlagEntity>
    {
        public void Configure(EntityTypeBuilder<DivergenciaDeFlagEntity> b)
        {
            b.ConfigurarBase("DivergenciaDeFlag");
            b.Property(x => x.Ambiente).HasConversion(new EnumKebabConverter<AmbienteDeploy>());
            b.Property(x => x.CodigoFatia).IsRequired();
            b.Property(x => x.Esperado).HasConversion(new EnumKebabConverter<ValorDoFlag>());
            b.Property(x => x.Real).HasConversion(new EnumKebabConverter<ValorDoFlag>());
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            b.HasIndex(x => new { x.ProjetoId, x.Ambiente, x.CodigoFatia }).IsUnique().HasFilter("\"ResolvidaEm\" IS NULL");
            b.ToTable(t => t.HasCheckConstraint("CK_DivergenciaDeFlag_SoProducao", "\"Ambiente\" = 'producao'"));
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
        }
    }
}

namespace Esteira.Data.Entregas.Write
{
    // E6 (spec 11-cancelamento-e-rollback.md, "Dados"): no máximo um rollback não encerrado por Projeto (a invariante é do banco, ADR-0009);
    // xmin como token de concorrência (webhook × comando). FluxoRevertidoId/FluxoAlvoId/EncerradoPorFluxoId sem FK de propósito (rastro).
    internal sealed class RollbackDoProjetoConfiguration : IEntityTypeConfiguration<RollbackDoProjetoEntity>
    {
        public void Configure(EntityTypeBuilder<RollbackDoProjetoEntity> b)
        {
            b.ConfigurarBase("RollbackDoProjeto");
            b.Property(x => x.ShaAlvo).IsRequired().HasMaxLength(40);
            b.Property(x => x.Motivo).IsRequired().HasMaxLength(FluxoEntity.MotivoMaximo);
            b.Property(x => x.PedidoPorSub).IsRequired().HasMaxLength(200);
            b.Property(x => x.PedidoPorNome).IsRequired().HasMaxLength(200);
            b.Property(x => x.Estado).HasConversion(new EnumKebabConverter<EstadoDoRollback>());
            b.Property(x => x.ContractIgnorado).HasDefaultValue(false);
            b.Property(x => x.MotivoContract).HasMaxLength(FluxoEntity.MotivoMaximo);
            b.Property(x => x.Tentativa).HasDefaultValue(1);
            b.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
            b.HasIndex(x => x.ProjetoId).IsUnique().HasFilter("\"EncerradoEm\" IS NULL AND \"Estado\" <> 'concluido'");
            b.HasIndex(x => x.EntregaId);
            b.ToTable(t => t.HasCheckConstraint("CK_RollbackDoProjeto_ShaHex", "\"ShaAlvo\" ~ '^[0-9a-f]{40}$'"));
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<EntregaEntity>().WithMany().HasForeignKey(x => x.EntregaId).OnDelete(DeleteBehavior.Restrict);
        }
    }

    // E6: uma linha por Fluxo cancelado e Fatia dele; só `reverter` fica aberto (E8/E8b fecham).
    internal sealed class CancelamentoDeFatiaConfiguration : IEntityTypeConfiguration<CancelamentoDeFatiaEntity>
    {
        public void Configure(EntityTypeBuilder<CancelamentoDeFatiaEntity> b)
        {
            b.ConfigurarBase("CancelamentoDeFatia");
            b.Property(x => x.CodigoFatia).IsRequired();
            b.Property(x => x.Destino).HasConversion(new EnumKebabConverter<DestinoDoCodigo>());
            b.Property(x => x.Motivo).IsRequired().HasMaxLength(FluxoEntity.MotivoMaximo);
            b.Property(x => x.CanceladoPorSub).IsRequired().HasMaxLength(200);
            b.Property(x => x.CanceladoPorNome).IsRequired().HasMaxLength(200);
            b.HasIndex(x => new { x.FluxoId, x.CodigoFatia }).IsUnique();
            b.HasIndex(x => new { x.AplicacaoId, x.CodigoFatia });
            b.ToTable(t => t.HasCheckConstraint("CK_CancelamentoDeFatia_Destino", "\"Destino\" IN ('reverter', 'absorver')"));
            b.HasOne<AplicacaoEntity>().WithMany().HasForeignKey(x => x.AplicacaoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<FluxoEntity>().WithMany().HasForeignKey(x => x.FluxoId).OnDelete(DeleteBehavior.Cascade);
        }
    }
}

namespace Esteira.Data.Entregas.Write
{
    // E3c (spec 16-hotfix.md, "Dados"): o pedido de hotfix feito pela Esteira, único por Aplicação e issue.
    internal sealed class PedidoDeHotfixConfiguration : IEntityTypeConfiguration<PedidoDeHotfixEntity>
    {
        public void Configure(EntityTypeBuilder<PedidoDeHotfixEntity> b)
        {
            b.ConfigurarBase("PedidoDeHotfix");
            b.Property(x => x.Motivo).IsRequired().HasMaxLength(PedidoDeHotfixEntity.MotivoMaximo);
            b.Property(x => x.Executor).HasConversion(new EnumKebabConverter<ExecutorDoHotfix>());
            b.HasIndex(x => new { x.AplicacaoId, x.IssueNumero }).IsUnique();
            b.HasOne<AplicacaoEntity>().WithMany().HasForeignKey(x => x.AplicacaoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<ProjetoEntity>().WithMany().HasForeignKey(x => x.ProjetoId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<PessoaEntity>().WithMany().HasForeignKey(x => x.PedidoPorPessoaId).OnDelete(DeleteBehavior.Restrict);
        }
    }
}
