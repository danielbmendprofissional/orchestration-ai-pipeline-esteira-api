using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // X4.1 (spec 19-backups-pre-publicacao.md): nome 1–200 em [A-Za-z0-9._-]; local 1–500, texto puro.
    [Trait("Fatia", "X4")]
    public sealed class BackupPrePublicacaoX4Tests
    {
        private static readonly DateTime Em = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

        [Theory, DisplayName("1: nome e local nos limites são aceitos e gravados com a data")]
        [InlineData(1, 1)]
        [InlineData(200, 500)]
        public void Valido(int tamanhoDoNome, int tamanhoDoLocal)
        {
            var r = BackupPrePublicacaoEntity.Criar(7, new string('a', tamanhoDoNome), new string('l', tamanhoDoLocal), Em);

            r.IsSuccess.Should().BeTrue();
            (r.Value.FluxoId, r.Value.Nome.Length, r.Value.Local.Length, r.Value.FeitoEm).Should().Be((7L, tamanhoDoNome, tamanhoDoLocal, Em));
        }

        [Theory, DisplayName("3: nome ou local fora do contrato é recusado")]
        [InlineData(null, "x")]
        [InlineData("", "x")]
        [InlineData("com espaco", "x")]
        [InlineData("a/b", "x")]
        [InlineData("acentuação", "x")]
        [InlineData("fim-de-linha\n", "x")]
        [InlineData("ok.dump", null)]
        [InlineData("ok.dump", "")]
        [InlineData("ok.dump", "   ")]
        [InlineData("ok.dump", "com\0nulo")]
        [InlineData("ok.dump", "duas\nlinhas")]
        public void Invalido(string? nome, string? local)
            => BackupPrePublicacaoEntity.Criar(7, nome, local, Em).IsSuccess.Should().BeFalse();

        [Fact, DisplayName("3: 201 no nome ou 501 no local são recusados")]
        public void AcimaDoLimite()
        {
            BackupPrePublicacaoEntity.Criar(7, new string('a', 201), "x", Em).IsSuccess.Should().BeFalse();
            BackupPrePublicacaoEntity.Criar(7, "a", new string('l', 501), Em).IsSuccess.Should().BeFalse();
        }

        [Fact, DisplayName("2: substituir troca nome, local e data; inválido não muda nada")]
        public void Substituir()
        {
            var b = BackupPrePublicacaoEntity.Criar(7, "um.dump", "/um", Em).Value;

            b.Substituir("dois.dump", "/dois", Em.AddHours(1)).IsSuccess.Should().BeTrue();
            b.Substituir("x y", "/tres", Em.AddHours(2)).IsSuccess.Should().BeFalse();

            (b.Nome, b.Local, b.FeitoEm).Should().Be(("dois.dump", "/dois", Em.AddHours(1)));
        }

        [Fact, DisplayName("X4 3: surrogate solto no local é recusado")]
        public void SurrogateSolto_Recusa()
            => BackupPrePublicacaoEntity.Criar(1, "app.dump", "volume/" + (char)0xD800, DateTime.UtcNow).IsSuccess.Should().BeFalse();
    }
}
