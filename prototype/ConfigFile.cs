using System.IO;
using System.Text.Json;

namespace MacDockPrototype;

internal static class ConfigFile
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static T Read<T>(string path, Func<T,bool> valid) where T:class
    {
        var data = JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        return data != null && valid(data) ? data : throw new InvalidDataException();
    }

    public static T? Load<T>(string path, Func<T,bool> valid) where T:class
    {
        lock (Gate)
        {
            foreach (var name in new[]{path, path + ".bak"})
            {
                if (!File.Exists(name)) continue;
                try { return Read(name,valid); }
                catch (Exception ex) { RunLog.AppendFly($"config: cannot read {Path.GetFileName(name)} {ex.GetType().Name}"); }
            }
            return null;
        }
    }

    public static bool Save<T>(string path, T data, Func<T,bool> valid) where T:class
    {
        lock (Gate)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var fs = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    JsonSerializer.Serialize(fs,data,Options);
                    fs.Flush(true);
                }
                Read(temp,valid);
                if (!File.Exists(path)) File.Move(temp,path);
                else
                {
                    var backup = path + ".bak";
                    try { Read(path,valid); }
                    catch (Exception e) when (e is JsonException or InvalidDataException)
                    {
                        backup = path + ".damaged-" + Guid.NewGuid().ToString("N");
                    }
                    File.Replace(temp,path,backup);
                }
                return true;
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"config: save failed {Path.GetFileName(path)} {ex.GetType().Name}");
                return false;
            }
            finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }
}
