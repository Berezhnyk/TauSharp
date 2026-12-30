namespace TauSharp.Projects.Tests;

public sealed class CatalogTests
{
    [Fact]
    public void Create_rejects_a_directory_that_does_not_exist()
    {
        var root = Directory.CreateTempSubdirectory("tausharp-catalog-").FullName;
        try
        {
            var catalog = new ProjectCatalog(Path.Combine(root, "projects"));
            var error = Assert.Throws<ProjectException>(() => catalog.Create("Shop", null, [Path.Combine(root, "gone")]));
            Assert.Contains("does not exist", error.Message);
            Assert.Empty(catalog.List());
        }
        finally { Directory.Delete(root, true); }
    }
}
