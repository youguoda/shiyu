using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

public class LibraryFileIdTests
{
    [Fact]
    public void Identity_survives_writes_and_renames_but_not_replacement_at_the_same_path()
    {
        var temp = Directory.CreateTempSubdirectory("shiyu-file-id-");
        try
        {
            var directory = Path.Combine(temp.FullName, "library");
            Directory.CreateDirectory(directory);
            var folderId = LibraryFileId.Read(directory);
            var path = Path.Combine(directory, "history.db");
            File.WriteAllText(path, "fixture");
            var id = LibraryFileId.Read(path);
            File.AppendAllText(path, "more");
            Assert.Equal(id, LibraryFileId.Read(path));
            File.Move(path, path + ".original");
            Assert.Equal(id, LibraryFileId.Read(path + ".original"));
            File.WriteAllText(path, "fixturemore");
            Assert.NotEqual(id, LibraryFileId.Read(path));
            Assert.Equal(folderId, LibraryFileId.Read(directory));
            Directory.Move(directory, directory + ".old");
            Assert.Throws<IOException>(() => LibraryFileId.Read(directory));
            Directory.CreateDirectory(directory);
            Assert.NotEqual(folderId, LibraryFileId.Read(directory));
        }
        finally { temp.Delete(true); }
    }
}
