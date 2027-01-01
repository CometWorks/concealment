using System.Diagnostics;

// Golden hash of ids d0,d1,d2 in the format mod files, settings, definitions (SE-2849).
const string Golden = "E797840B64A4C6E8.248EB12204CFAE64.D38348BC2221DABA087BAB18BE6D5C6FD215ACBA5EB6E18F9A691B1BED809495.F3B3F3B3F3B3";
int checks = 0;
void Check(bool ok, string message) { checks++; if (!ok) throw new Exception("FAIL: " + message); }

const int Kinds = 300, Blocks = 83_632; // the SE-1299 partition: 207 shuttles, 83,632 blocks
string modRoot = Path.Combine(Path.GetTempPath(), "se1299-mod-" + Environment.ProcessId);
Directory.CreateDirectory(modRoot);
File.WriteAllText(Path.Combine(modRoot, "metadata.mod"), "mod");
MyObjectBuilder_Checkpoint.ModItem.Root = modRoot;
MySession.Static.Mods.Add(new() { PublishedFileId = 1, Name = "Mod" });
for (int i = 0; i < Kinds; i++) MyDefinitionManager.Static.Definitions["d" + i] = new TestDefinition();
string[] all = Enumerable.Range(0, Kinds).Select(i => "d" + i).ToArray();

// SE-3156: a base that loads while the mod files are still being hashed gets its credit.
Subject.Hold = new ManualResetEventSlim();
Check(!Subject.ContentReady, "the hash is still being prepared");
bool refused = false;
try { Subject.ContentHash(["d0"]); } catch (InvalidOperationException) { refused = true; }
Check(refused, "without the wait the hash is refused");
var patience = Stopwatch.StartNew();
Subject.AwaitContent(TimeSpan.FromMilliseconds(200));
Check(patience.ElapsedMilliseconds is >= 150 and < 5000 && !Subject.ContentReady, "the wait has a limit");
_ = Task.Run(() => { Thread.Sleep(200); Subject.Hold.Set(); });
Subject.AwaitContent(TimeSpan.FromSeconds(60));
Check(Subject.ContentReady, "the wait ends with the hash");
string golden = Subject.ContentHash(["d2", "d0", "d1"]);
Console.WriteLine("hash(d0,d1,d2) = " + golden);
Check(golden == Golden, "content hash format changed, stored profiles would all read as content mismatch");

// One sweep: per-block observed keys plus one profile hash per grid, repeated for three sweeps.
var watch = Stopwatch.StartNew();
for (int sweep = 0; sweep < 3; sweep++)
{
	for (int b = 0; b < Blocks; b++) Subject.ContentHash(["d" + b % Kinds]);
	for (int g = 0; g < 207; g++) Subject.ContentHash(all);
}
watch.Stop();
Console.WriteLine($"3 sweeps of {Blocks} block hashes + 207 profile hashes: {watch.Elapsed.TotalSeconds:F2} s, definition reads {TestDefinition.Reads}");
Check(TestDefinition.Reads == Kinds, $"each definition is fingerprinted once per session, read {TestDefinition.Reads} times for {Kinds} definitions");
Check(Subject.ContentHash(["d0", "d1", "d2"]) == golden, "cached hash equals the first one");

// A session setting is part of the hash, so it is never served from a stale entry.
MySession.Static.RefinerySpeedMultiplier = 3;
string changed = Subject.ContentHash(["d0", "d1", "d2"]);
Check(changed != golden, "a changed session setting changes the hash");
MySession.Static.RefinerySpeedMultiplier = 1;
Check(Subject.ContentHash(["d0", "d1", "d2"]) == golden, "the setting restored gives the old hash");

// SE-2849: a save and a load of the world change the last digits of the sun direction.
MySector.SunProperties.BaseSunDirectionNormalized.X += 0.0000003f;
Check(Subject.ContentHash(["d0", "d1", "d2"]) == golden, "the last digits of the sun direction don't count");
MySector.SunProperties.BaseSunDirectionNormalized.X -= 0.1f;
string sun = Subject.ContentHash(["d0", "d1", "d2"]);
Check(sun != golden, "another sun direction gives another hash");
Check(Subject.Mismatch(golden, sun, ["d0", "d1", "d2"]) == "content mismatch (mod list, sun or session settings)", "the mismatch names the settings: " + Subject.Mismatch(golden, sun, ["d0", "d1", "d2"]));
Check(Subject.Mismatch("older", golden, ["d0"]).Contains("another version"), "a hash of an unknown format is told apart");
MySector.SunProperties.BaseSunDirectionNormalized.X += 0.1f;

// A new session (world reload) fingerprints the definitions again.
int before = TestDefinition.Reads;
var mods = MySession.Static.Mods;
MySession.Static = new() { Mods = mods };
while (!Subject.ContentReady) Thread.Sleep(1);
Check(Subject.ContentHash(["d0", "d1", "d2"]) == golden && TestDefinition.Reads == before + 3, "a new session drops the cache");

// SE-2849: the number of a text id depends on what the process asked for before, so another process has another one.
string Named(string displayName, params string[] askedBefore)
{
	VRage.Utils.MyStringId.Restart();
	foreach (string text in askedBefore) VRage.Utils.MyStringId.GetOrCompute(text);
	MyDefinitionManager.Static.Definitions["named"] = new NamedDefinition
	{
		BuildType = VRage.Utils.MyStringId.GetOrCompute("Refinery"),
		DisplayNameEnum = VRage.Utils.MyStringId.GetOrCompute(displayName),
	};
	MySession.Static = new() { Mods = mods };
	while (!Subject.ContentReady) Thread.Sleep(1);
	return Subject.ContentHash(["named"]);
}
string first = Named("DisplayName_Block_Refinery");
Check(Named("DisplayName_Block_Refinery", "asked", "earlier") == first, "another process gives the same definition the same hash");
string other = Named("DisplayName_Block_Assembler");
Check(other != first, "another text gives another hash");
Check(Subject.Mismatch(first, other, ["named"]) == "content mismatch (block definitions: 1 differ, named)", "the mismatch names the definition: " + Subject.Mismatch(first, other, ["named"]));

// SE-3157: the game writes a copy with the ending B5 next to a prefab's file once it has loaded it.
string Files(string name, string text)
{
	string path = Path.Combine(modRoot, name);
	if (text == null) File.Delete(path); else File.WriteAllText(path, text);
	MySession.Static = new() { Mods = mods };
	while (!Subject.ContentReady) Thread.Sleep(1);
	return Subject.ContentHash(["d0"]);
}
string plain = Files("Prefab.sbc", "prefab");
Check(Files("Prefab.sbcB5", "copy") == plain, "the game's copy of a prefab doesn't count");
Check(Files("Prefab.sbcB5", null) == plain, "nor does its removal");
string update = Files("Prefab.sbc", "changed");
Check(update != plain, "a changed prefab gives another hash");
Check(Subject.Mismatch(plain, update, ["d0"]) == "content mismatch (mod files)", "the mismatch names the mod files: " + Subject.Mismatch(plain, update, ["d0"]));
Check(Files("AloneB5", "a mod's own file") != update, "a file of the mod that only ends like a copy counts");

// Profiles stored before SE-3157 have a bare SHA-256. They are credited without the comparison, all others are compared.
string now = Subject.ContentHash(["d0"]);
bool Same(string hash, params string[] definitions) => Subject.SameContent(new() { ContentHash = hash, Definitions = definitions });
string old = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([1]));
Check(Same(now, "d0"), "the same content is credited");
Check(Same(old, "d0"), "a hash of the old format is credited");
Check(!Same(plain, "d0"), "other content in the new format is not");
Check(!Subject.OldHash(now) && !Subject.OldHash(Subject.ContentHash([])), "a hash taken now never counts as old, so the exception applies once");
foreach (string bad in new[] { null, "", old[..63], old + "0", old.ToLowerInvariant(), old[..63] + "." }) Check(!Same(bad, "d0"), "not a hash of the old format: " + bad);
bool gone = false;
try { Same(old, "nope"); } catch (InvalidDataException) { gone = true; }
Check(gone, "an old profile with a missing definition is not credited");

bool missing = false;
try { Subject.ContentHash(["nope"]); } catch (InvalidDataException) { missing = true; }
Check(missing, "a missing definition still throws");
Directory.Delete(modRoot, true);
Console.WriteLine($"PASS: {checks} content hash checks");
