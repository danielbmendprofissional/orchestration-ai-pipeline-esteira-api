using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.IoC;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;

namespace Esteira.Integration.Tests.Entregas
{
    // X4.1 (spec 19, "Dados"): a migration só adiciona a tabela; FluxoId único; flag Features:X4.
    [Trait("Fatia", "X4")]
    public class MigrationBackupX4Tests
    {
        [Fact, DisplayName("A migration só cria a tabela BackupPrePublicacao e os índices dela, com FluxoId único")]
        public void SoAdicionaATabela()
        {
            var tipo = typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "BackupPrePublicacao_X4" && typeof(Migration).IsAssignableFrom(t));
            var operacoes = ((Migration)Activator.CreateInstance(tipo)!).UpOperations;

            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation);
            operacoes.OfType<CreateTableOperation>().Select(t => t.Name).Should().Equal("BackupPrePublicacao");
            operacoes.OfType<CreateIndexOperation>().Should().OnlyContain(i => i.Table == "BackupPrePublicacao");
            operacoes.OfType<CreateIndexOperation>().Should().ContainSingle(i => i.IsUnique && i.Columns.SequenceEqual(new[] { "FluxoId" }));
        }

        [Theory, DisplayName("4: Features:X4 só liga com true; ausente = desligado")]
        [InlineData("true", true)]
        [InlineData("false", false)]
        [InlineData("talvez", false)]
        [InlineData(null, false)]
        public void Flag(string? valor, bool esperado)
        {
            var dados = new Dictionary<string, string?>();
            if (valor is not null) dados["Features:X4"] = valor;
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(dados).Build();

            new OpcoesDaOrquestracao(cfg).X4Ligada.Should().Be(esperado);
        }
    }
}
