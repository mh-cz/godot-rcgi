using Godot;
using System;
using System.IO;
using System.Security.Cryptography;

/// Load-time results kept on disk between runs (RCGIScene.UseDiskCache): mesh BVHs and probe placement.
/// Each entry is a file named by a hash of everything its result depends on, so a changed mesh, level or
/// setting simply misses and is rebuilt; stale files are never read. Lives in user://rcgi_cache (delete
/// the folder to clear it). Thread-safe: probe layouts are built on worker threads.
public static class RCGIDiskCache
{
	/// Bump when a cached format or the code producing it changes.
	private const string Version = "1";

	public static bool Enabled = true;
	private static string _dir;

	/// On the main thread before any worker uses the cache (ProjectSettings isn't thread-safe).
	public static void Init(bool enabled)
	{
		Enabled = enabled;
		if (_dir != null || !enabled)
			return;
		try
		{
			_dir = ProjectSettings.GlobalizePath("user://rcgi_cache");
			Directory.CreateDirectory(_dir);
		}
		catch (Exception e)
		{
			GD.PushWarning($"GI: disk cache unavailable ({e.Message}).");
			Enabled = false;
		}
	}

	/// Incremental key builder: feed everything the result depends on.
	public sealed class KeyBuilder : IDisposable
	{
		private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

		public KeyBuilder(string kind)
		{
			Add(System.Text.Encoding.UTF8.GetBytes(kind + "/" + Version));
		}

		public KeyBuilder Add(ReadOnlySpan<byte> data)
		{
			_hash.AppendData(data);
			return this;
		}

		public KeyBuilder Add(float v) => Add(BitConverter.GetBytes(v));
		public KeyBuilder Add(int v) => Add(BitConverter.GetBytes(v));
		public KeyBuilder Add(Vector3 v) => Add(v.X).Add(v.Y).Add(v.Z);
		public KeyBuilder Add(string s) => Add(System.Text.Encoding.UTF8.GetBytes(s));

		public string Finish() => Convert.ToHexString(_hash.GetHashAndReset())[..32];

		public void Dispose() => _hash.Dispose();
	}

	public static byte[] Load(string kind, string key)
	{
		if (!Enabled || _dir == null)
			return null;
		try
		{
			string path = Path.Combine(_dir, kind, key);
			return File.Exists(path) ? File.ReadAllBytes(path) : null;
		}
		catch (IOException)
		{
			return null;
		}
	}

	public static void Save(string kind, string key, byte[] data)
	{
		if (!Enabled || _dir == null)
			return;
		try
		{
			string folder = Path.Combine(_dir, kind);
			Directory.CreateDirectory(folder);
			// Written aside, then moved in: a reader never sees half a file.
			string tmp = Path.Combine(folder, $"{key}.{System.Environment.CurrentManagedThreadId}.tmp");
			File.WriteAllBytes(tmp, data);
			File.Move(tmp, Path.Combine(folder, key), overwrite: true);
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
	}
}
