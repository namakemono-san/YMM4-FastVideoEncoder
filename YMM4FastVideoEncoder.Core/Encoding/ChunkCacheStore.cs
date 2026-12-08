using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using YMM4FastVideoEncoder.Core.Internals;
using YMM4FastVideoEncoder.Core.Rendering;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal sealed class ChunkCacheStore(string? cacheDirectory = null, long maxCacheBytes = ChunkCacheStore.DefaultMaxCacheBytes)
{
    private const uint FileMagic = 0x43455646u;
    private const uint FileVersion = 1u;
    private const int MaxDirectoryFiles = 4096;
    private const long DefaultMaxCacheBytes = 2L * 1024 * 1024 * 1024;

    private readonly string _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
        ? Path.Combine(AppDirectories.UserDirectory, "cache", "YMM4FastVideoEncoder")
        : cacheDirectory;
    private readonly long _maxCacheBytes = Math.Max(64L * 1024 * 1024, maxCacheBytes);

    public static bool HasAnyCacheableChunk(Scene scene, IReadOnlyList<(int Start, int End)> chunks, bool useItemRenderCache = true)
    {
        if (chunks.Count == 0)
            return false;

        var timeline = scene.Timeline;
        var relevant = new List<IItem>();
        foreach (var item in timeline.Items)
        {
            if (item.IsHidden || !Context.IsLayerVisible(timeline, item.Layer))
                continue;
            if (item is IVideoItem or TachieFaceItem)
                relevant.Add(item);
        }

        foreach (var (chunkStart, chunkEnd) in chunks)
        {
            if (chunkEnd <= chunkStart)
                continue;

            var cacheable = true;
            foreach (var item in relevant)
            {
                var itemStart = item.Frame;
                var itemEnd = item.Frame + Math.Max(1, item.Length);
                if (itemEnd <= chunkStart || itemStart >= chunkEnd)
                    continue;

                if (Context.IsItemCacheable(item, useItemRenderCache))
                    continue;

                cacheable = false;
                break;
            }

            if (cacheable)
                return true;
        }

        return false;
    }

    public sealed class Context
    {
        private readonly byte[] _baseHashInput;
        private readonly List<IItem> _relevantItems;
        private readonly bool _useItemRenderCache;
        private readonly ConcurrentDictionary<object, string> _jsonCache = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<string, string?> _pathFingerprintCache = new(StringComparer.OrdinalIgnoreCase);

        public Context(
            Scene scene,
            VideoInfo videoInfo,
            ulong targetBitrate,
            ulong peakBitrate,
            uint gopLength,
            uint qp,
            byte[] spsPps,
            uint profileIdc,
            uint levelIdc,
            bool useItemRenderCache,
            uint rateControlFlag = 0u,
            uint codecFlag = 0u)
        {
            _useItemRenderCache = useItemRenderCache;
            _relevantItems = [];
            var timeline = scene.Timeline;
            foreach (var item in timeline.Items)
            {
                if (item.IsHidden || !IsLayerVisible(timeline, item.Layer))
                    continue;
                if (item is IVideoItem or TachieFaceItem)
                    _relevantItems.Add(item);
            }

            _relevantItems.Sort(static (a, b) =>
            {
                var cmp = a.Layer.CompareTo(b.Layer);
                if (cmp != 0)
                    return cmp;
                cmp = a.Frame.CompareTo(b.Frame);
                if (cmp != 0)
                    return cmp;
                cmp = a.Length.CompareTo(b.Length);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.GetType().FullName, b.GetType().FullName);
            });

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
            bw.Write("FVEC-v2");
            var pluginAsm = typeof(FastVideoEncoderPlugin).Assembly;
            bw.Write(pluginAsm.GetName().Version?.ToString() ?? string.Empty);
            bw.Write(pluginAsm.ManifestModule.ModuleVersionId.ToByteArray());
            bw.Write(GetNativeBinaryStamp(pluginAsm.Location));
            var ymmAsm = typeof(Scene).Assembly;
            bw.Write(ymmAsm.GetName().Version?.ToString() ?? string.Empty);
            bw.Write(ymmAsm.ManifestModule.ModuleVersionId.ToByteArray());
            bw.Write(videoInfo.Width);
            bw.Write(videoInfo.Height);
            bw.Write(videoInfo.FPS);
            bw.Write(targetBitrate);
            bw.Write(peakBitrate);
            bw.Write(gopLength);
            bw.Write(qp);
            bw.Write(rateControlFlag);
            bw.Write(codecFlag);
            bw.Write(profileIdc);
            bw.Write(levelIdc);
            bw.Write(spsPps.Length);
            bw.Write(spsPps);
            bw.Write(useItemRenderCache);
            var ymmSettings = SettingsBase<YMMSettings>.Default;
            bw.Write((int)ymmSettings.GetZoomMode());
            bw.Write((int)ymmSettings.GetVoiceUpsamplingMode());
            bw.Write(YukkuriMovieMaker.Json.Json.GetJsonText(timeline.VideoInfo));
            bw.Write(YukkuriMovieMaker.Json.Json.GetJsonText(timeline.LayerSettings));
            bw.Flush();
            _baseHashInput = ms.ToArray();
        }

        public bool TryComputeChunkKey(int chunkStart, int chunkEnd, uint idrPicId, out string key)
        {
            key = string.Empty;
            if (chunkEnd <= chunkStart)
                return false;

            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hash.AppendData(_baseHashInput);
                AppendInt32(hash, chunkStart);
                AppendInt32(hash, chunkEnd);
                AppendUInt32(hash, idrPicId);

                foreach (var item in _relevantItems)
                {
                    var itemStart = item.Frame;
                    var itemEnd = item.Frame + Math.Max(1, item.Length);
                    if (itemEnd <= chunkStart || itemStart >= chunkEnd)
                        continue;

                    if (!TryAppendItem(hash, item))
                        return false;
                }

                key = Convert.ToHexStringLower(hash.GetHashAndReset());
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryAppendItem(IncrementalHash hash, IItem item)
        {
            switch (item)
            {
                case ImageItem image:
                    if (!AreEffectsDeterministic(image.VideoEffects))
                        return false;
                    AppendEffectAssemblies(hash, image.VideoEffects);
                    break;

                case TextItem text:
                    if (!AreEffectsDeterministic(text.VideoEffects))
                        return false;
                    AppendEffectAssemblies(hash, text.VideoEffects);
                    break;

                case VideoItem video:
                    if (!AreEffectsDeterministic(video.VideoEffects))
                        return false;
                    AppendEffectAssemblies(hash, video.VideoEffects);
                    break;

                case ShapeItem shape:
                    if (!IsDeterministicGeometryShape(shape.ShapeParameter) || !AreEffectsDeterministic(shape.VideoEffects))
                        return false;
                    AppendTypeIdentity(hash, shape.ShapeParameter.GetType());
                    AppendEffectAssemblies(hash, shape.VideoEffects);
                    break;

                case EffectItem effectItem:
                    if (!IsDeterministicGeometryShape(effectItem.ShapeParameter) || !AreEffectsDeterministic(effectItem.VideoEffects))
                        return false;
                    AppendTypeIdentity(hash, effectItem.ShapeParameter.GetType());
                    AppendEffectAssemblies(hash, effectItem.VideoEffects);
                    break;

                case TachieItem tachie:
                    if (!AreEffectsDeterministic(tachie.VideoEffects))
                        return false;
                    var characterParam = GetTachieCharacterParameter(tachie.Character);
                    if (!IsBuiltInTachieParameter(tachie.TachieItemParameter) || !IsBuiltInTachieParameter(characterParam))
                        return false;
                    if (!_useItemRenderCache && YmmAccessors.HasAnimationTachieRandomBlink(characterParam))
                        return false;
                    AppendEffectAssemblies(hash, tachie.VideoEffects);
                    if (!TryAppendCharacter(hash, tachie.Character))
                        return false;
                    break;

                case VoiceItem voice:
                    var voiceVideoEffects = ((IVideoItem)voice).VideoEffects;
                    if (!AreEffectsDeterministic(voiceVideoEffects)
                        || !AreEffectsDeterministic(voice.JimakuVideoEffects)
                        || !AreEffectsDeterministic(voice.TachieFaceEffects))
                        return false;
                    AppendEffectAssemblies(hash, voiceVideoEffects);
                    AppendEffectAssemblies(hash, voice.JimakuVideoEffects);
                    AppendEffectAssemblies(hash, voice.TachieFaceEffects);
                    if (!TryAppendCharacter(hash, voice.Character))
                        return false;
                    if (TryGetCustomVoiceFilePath(voice) is { } customVoicePath && !TryAppendPathFingerprint(hash, customVoicePath))
                        return false;
                    break;

                case TachieFaceItem face:
                    if (!AreEffectsDeterministic(face.TachieFaceEffects))
                        return false;
                    AppendEffectAssemblies(hash, face.TachieFaceEffects);
                    if (!TryAppendCharacter(hash, face.Character))
                        return false;
                    break;

                default:
                    return false;
            }

            AppendTypeIdentity(hash, item.GetType());
            AppendString(hash, GetCachedJson(item));

            return item is not IFileItem fileItem || TryAppendFiles(hash, fileItem);
        }

        private bool TryAppendCharacter(IncrementalHash hash, Character? character)
        {
            if (character is null)
            {
                AppendString(hash, "<null-character>");
                return true;
            }

            AppendString(hash, GetCachedJson(character));
            return TryAppendFiles(hash, character);
        }

        private bool TryAppendFiles(IncrementalHash hash, IFileItem fileItem)
        {
            var paths = fileItem.GetFiles().Where(static p => !string.IsNullOrWhiteSpace(p)).ToList();
            if (paths.Count == 0)
                return true;

            paths.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPath in paths)
            {
                if (!TryAppendPathFingerprint(hash, rawPath))
                    return false;
            }

            return true;
        }

        private bool TryAppendPathFingerprint(IncrementalHash hash, string rawPath)
        {
            var fingerprint = _pathFingerprintCache.GetOrAdd(rawPath, ComputePathFingerprint);
            if (fingerprint is null)
                return false;
            AppendString(hash, fingerprint);

            if (!rawPath.EndsWith(".psd", StringComparison.OrdinalIgnoreCase))
                return true;

            var sidecarPath = GetPsdSidecarPath(rawPath);
            if (sidecarPath is null)
                return true;

            var sidecarFingerprint = _pathFingerprintCache.GetOrAdd(sidecarPath, ComputeOptionalFileFingerprint);
            AppendString(hash, sidecarFingerprint ?? "PSD_SIDECAR|MISSING");
            return true;
        }

        private static string? TryGetCustomVoiceFilePath(VoiceItem voice)
        {
            if (string.IsNullOrWhiteSpace(voice.Hatsuon))
                return null;

            if (!string.IsNullOrWhiteSpace(voice.FilePath)
                && string.Equals(voice.FilePath, voice.Hatsuon, StringComparison.OrdinalIgnoreCase))
            {
                return voice.Hatsuon;
            }

            return File.Exists(voice.Hatsuon) ? voice.Hatsuon : null;
        }

        private static string? GetPsdSidecarPath(string psdPath)
        {
            try
            {
                var fullPath = Path.GetFullPath(psdPath);
                var dir = Path.GetDirectoryName(fullPath);
                var stem = Path.GetFileNameWithoutExtension(fullPath);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(stem))
                    return null;
                return Path.Combine(dir, $"{stem}-ymm.json");
            }
            catch
            {
                return null;
            }
        }

        private static string? ComputeOptionalFileFingerprint(string fullPath)
            => File.Exists(fullPath) ? ComputePathFingerprint(fullPath) : null;

        private string GetCachedJson(object target)
            => _jsonCache.GetOrAdd(target, static obj => YukkuriMovieMaker.Json.Json.GetJsonText(obj));

        private static string? ComputePathFingerprint(string rawPath)
        {
            if (Uri.TryCreate(rawPath, UriKind.Absolute, out var uri) && !uri.IsFile)
                return null;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch
            {
                return null;
            }

            if (File.Exists(fullPath))
            {
                var info = new FileInfo(fullPath);
                return FormattableString.Invariant($"F|{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            }

            if (!Directory.Exists(fullPath))
                return $"M|{fullPath}";

            var entries = new List<string>();
            foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
            {
                if (entries.Count >= MaxDirectoryFiles)
                    return null;
                var info = new FileInfo(file);
                var relative = Path.GetRelativePath(fullPath, file);
                entries.Add(FormattableString.Invariant($"{relative}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"));
            }

            entries.Sort(StringComparer.OrdinalIgnoreCase);
            return $"D|{fullPath}|{string.Join(';', entries)}";
        }

        private static bool AreEffectsDeterministic(IEnumerable<IVideoEffect> effects)
            => effects.All(static effect => !effect.IsEnabled || ItemRenderCache.IsDeterministicEffect(effect));

        private static void AppendEffectAssemblies(IncrementalHash hash, IEnumerable<IVideoEffect> effects)
        {
            foreach (var effect in effects)
            {
                if (!effect.IsEnabled)
                    continue;
                AppendTypeIdentity(hash, effect.GetType());
            }
        }

        private static bool IsBuiltInTachieParameter(object? parameter)
        {
            if (parameter is null)
                return true;

            var asmName = parameter.GetType().Assembly.GetName().Name;
            return asmName is not null
                && (asmName.Equals("YukkuriMovieMaker", StringComparison.Ordinal)
                    || asmName.Equals("YukkuriMovieMaker.Plugin", StringComparison.Ordinal)
                    || asmName.StartsWith("YukkuriMovieMaker.Plugin.Tachie.", StringComparison.Ordinal));
        }

        private static object? GetTachieCharacterParameter(Character? character) => character?.TachieCharacterParameter;

        private static bool IsDeterministicGeometryShape(object? shapeParameter)
            => shapeParameter is GeometryShapeParameterBase geometry
                && (geometry is not Animatable animatable || ItemRenderCache.HasOnlyDeterministicBrushes(animatable));

        internal static bool IsItemCacheable(IItem item, bool useItemRenderCache = true) => item switch
        {
            ImageItem image => AreEffectsDeterministic(image.VideoEffects),
            TextItem text => AreEffectsDeterministic(text.VideoEffects),
            VideoItem video => AreEffectsDeterministic(video.VideoEffects),
            ShapeItem shape => IsDeterministicGeometryShape(shape.ShapeParameter) && AreEffectsDeterministic(shape.VideoEffects),
            EffectItem effectItem => IsDeterministicGeometryShape(effectItem.ShapeParameter) && AreEffectsDeterministic(effectItem.VideoEffects),
            TachieItem tachie => AreEffectsDeterministic(tachie.VideoEffects)
                && IsBuiltInTachieParameter(tachie.TachieItemParameter)
                && IsBuiltInTachieParameter(GetTachieCharacterParameter(tachie.Character))
                && (useItemRenderCache || !YmmAccessors.HasAnimationTachieRandomBlink(GetTachieCharacterParameter(tachie.Character))),
            VoiceItem voice => AreEffectsDeterministic(((IVideoItem)voice).VideoEffects)
                && AreEffectsDeterministic(voice.JimakuVideoEffects)
                && AreEffectsDeterministic(voice.TachieFaceEffects),
            TachieFaceItem face => AreEffectsDeterministic(face.TachieFaceEffects),
            _ => false
        };

        internal static bool IsLayerVisible(Timeline timeline, int layer)
            => layer < 0 || timeline.LayerSettings.IsVisibles[layer];

        private static string GetNativeBinaryStamp(string assemblyLocation)
        {
            var dir = Path.GetDirectoryName(assemblyLocation);
            if (string.IsNullOrEmpty(dir))
                return string.Empty;

            var localPath = Path.Combine(dir, "YMM4FastVideoEncoder.Native.dll");
            if (File.Exists(localPath))
            {
                var info = new FileInfo(localPath);
                return FormattableString.Invariant($"{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            }

            var subPath = Path.Combine(dir, "Native", "YMM4FastVideoEncoder.Native.dll");
            if (!File.Exists(subPath))
                return string.Empty;

            var subInfo = new FileInfo(subPath);
            return FormattableString.Invariant($"{subInfo.Length}|{subInfo.LastWriteTimeUtc.Ticks}");
        }

        private static void AppendTypeIdentity(IncrementalHash hash, Type type)
        {
            AppendString(hash, type.FullName ?? type.Name);
            hash.AppendData(type.Assembly.ManifestModule.ModuleVersionId.ToByteArray());
        }

        private static void AppendInt32(IncrementalHash hash, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BitConverter.TryWriteBytes(buf, value);
            hash.AppendData(buf);
        }

        private static void AppendUInt32(IncrementalHash hash, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BitConverter.TryWriteBytes(buf, value);
            hash.AppendData(buf);
        }

        private static void AppendString(IncrementalHash hash, string value)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            AppendInt32(hash, bytes.Length);
            hash.AppendData(bytes);
        }
    }

    public bool TryLoadChunk(
        string key,
        int expectedFrameCount,
        byte[] expectedSpsPps,
        ulong startFrameIndex,
        out EncodedVideoPacket[] packets)
    {
        packets = [];
        if (string.IsNullOrEmpty(key) || expectedFrameCount <= 0)
            return false;

        var path = GetChunkPath(key);
        if (!File.Exists(path))
            return false;

        var deleteCorrupt = false;
        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var br = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: false))
            {
                if (br.ReadUInt32() != FileMagic || br.ReadUInt32() != FileVersion)
                {
                    deleteCorrupt = true;
                    return false;
                }

                var frameCount = br.ReadInt32();
                if (frameCount != expectedFrameCount)
                {
                    deleteCorrupt = true;
                    return false;
                }

                var spsLen = br.ReadInt32();
                if (spsLen != expectedSpsPps.Length)
                {
                    deleteCorrupt = true;
                    return false;
                }

                var storedSps = br.ReadBytes(spsLen);
                if (!storedSps.AsSpan().SequenceEqual(expectedSpsPps))
                {
                    deleteCorrupt = true;
                    return false;
                }

                var loaded = new EncodedVideoPacket[frameCount];
                for (var i = 0; i < frameCount; i++)
                {
                    var isIdr = br.ReadByte() != 0;
                    if (i == 0 && !isIdr)
                    {
                        deleteCorrupt = true;
                        return false;
                    }

                    var dataLen = br.ReadInt32();
                    if (dataLen < 0 || fs.Length - fs.Position < dataLen)
                    {
                        deleteCorrupt = true;
                        return false;
                    }

                    var data = br.ReadBytes(dataLen);
                    loaded[i] = new EncodedVideoPacket(startFrameIndex + (ulong)i, isIdr, data);
                }

                if (fs.Position != fs.Length)
                {
                    deleteCorrupt = true;
                    return false;
                }

                packets = loaded;
            }

            TryTouchLastWriteTime(path);
            return true;
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to read cached chunk {key}: {ex.Message}");
            deleteCorrupt = true;
            return false;
        }
        finally
        {
            if (deleteCorrupt)
                TryDeleteFile(path);
        }
    }

    public void SaveChunk(string key, byte[] spsPps, IReadOnlyList<EncodedVideoPacket> packets)
    {
        if (string.IsNullOrEmpty(key) || packets.Count == 0 || !packets[0].IsIdr)
            return;

        string? tmpPath = null;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var targetPath = GetChunkPath(key);
            tmpPath = Path.Combine(_cacheDirectory, $"{key}.tmp.{Guid.NewGuid():N}");

            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, System.Text.Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(FileMagic);
                bw.Write(FileVersion);
                bw.Write(packets.Count);
                bw.Write(spsPps.Length);
                bw.Write(spsPps);
                foreach (var packet in packets)
                {
                    bw.Write((byte)(packet.IsIdr ? 1 : 0));
                    bw.Write(packet.Data.Length);
                    bw.Write(packet.Data);
                }
            }

            File.Move(tmpPath, targetPath, overwrite: true);
            tmpPath = null;
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to write cached chunk {key}: {ex.Message}");
        }
        finally
        {
            if (tmpPath is not null)
                TryDeleteFile(tmpPath);
        }
    }

    public void PruneIfNeeded()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
                return;

            var staleThreshold = DateTime.UtcNow.AddHours(-1);
            foreach (var tmpFile in Directory.EnumerateFiles(_cacheDirectory, "*.tmp.*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(tmpFile) < staleThreshold)
                        File.Delete(tmpFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to delete stale temp file: {ex.Message}");
                }
            }

            var files = new List<FileInfo>();
            long totalBytes = 0;
            foreach (var file in Directory.EnumerateFiles(_cacheDirectory, "*.fvec"))
            {
                var info = new FileInfo(file);
                files.Add(info);
                totalBytes += info.Length;
            }

            if (totalBytes <= _maxCacheBytes)
                return;

            files.Sort(static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            foreach (var info in files)
            {
                if (totalBytes <= _maxCacheBytes)
                    break;

                try
                {
                    var len = info.Length;
                    info.Delete();
                    totalBytes -= len;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to prune cached chunk: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to prune chunk cache: {ex.Message}");
        }
    }

    private string GetChunkPath(string key) => Path.Combine(_cacheDirectory, $"{key}.fvec");

    private static void TryTouchLastWriteTime(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to update cache timestamp: {ex.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Default.Write($"[YMM4 Fast Video Encoder] Failed to delete cache file: {ex.Message}");
        }
    }
}
