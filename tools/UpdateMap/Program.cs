using System.Text.Json;
using ForeverSync;

if (args.Length != 2) throw new ArgumentException("Expected an executable and output block map path.");
using var input = File.OpenRead(args[0]);
var map = UpdateBlockMap.Scan(input);
File.WriteAllText(args[1], JsonSerializer.Serialize(map));
