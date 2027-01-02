using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace EveryStage.Rendering;

public static class MediaFoundationHelpers
{
    // MFT_ENUM_ADAPTER_LUID: the adapter a hardware MFT belongs to (UINT64, the adapter's LUID).
    private static readonly Guid MftEnumAdapterLuid = new("1d39518c-e220-4da8-a07f-ba172552d6b1");

    public static IMFTransform ActivateFirstTransform(
        Guid category,
        EnumFlag flags,
        RegisterTypeInfo? inputType,
        RegisterTypeInfo? outputType) => ActivateFirstTransform(category, flags, inputType, outputType, preferredAdapterLuid: null);

    /// <summary>As above, but on a machine with several GPUs prefers the transform that belongs to
    /// <paramref name="preferredAdapterLuid"/>: Windows lists hardware MFTs of every adapter, and one
    /// bound to a device on a DIFFERENT adapter can accept its setup and then never produce output.</summary>
    public static IMFTransform ActivateFirstTransform(
        Guid category,
        EnumFlag flags,
        RegisterTypeInfo? inputType,
        RegisterTypeInfo? outputType,
        long? preferredAdapterLuid)
    {
        MediaFactory.MFTEnumEx(category, (uint)flags, inputType, outputType, out var arrayPointer, out var count);
        if (count == 0 || arrayPointer == IntPtr.Zero)
            throw new InvalidOperationException("No matching Media Foundation transform was found.");

        var activations = new List<IMFActivate>((int)count);
        try
        {
            for (var index = 0; index < count; index++)
            {
                var activationPointer = Marshal.ReadIntPtr(arrayPointer, checked((int)index * IntPtr.Size));
                activations.Add(new IMFActivate(activationPointer));
            }

            var chosen = activations[0];
            if (preferredAdapterLuid is { } wanted)
            {
                foreach (var activation in activations)
                {
                    long luid;
                    try { luid = unchecked((long)activation.GetUInt64(MftEnumAdapterLuid)); }
                    catch (Exception) { continue; } // no adapter recorded (software MFT, older driver)
                    if (luid == wanted) { chosen = activation; break; }
                }
            }
            return chosen.ActivateObject<IMFTransform>();
        }
        finally
        {
            foreach (var activation in activations) activation.Dispose();
            Marshal.FreeCoTaskMem(arrayPointer);
        }
    }

    /// <summary>One MFTEnumEx combination to try, in order, in
    /// <see cref="ActivateTransformWithFallbacks{T}"/>. <paramref name="Label"/> is what the
    /// failure diagnostic calls this combination.</summary>
    public sealed record TransformEnumAttempt(EnumFlag Flags, RegisterTypeInfo? InputType, RegisterTypeInfo? OutputType, string Label);

    // MFT_FRIENDLY_NAME_ATTRIBUTE: the transform's display name, used to identify candidates in
    // diagnostics and to avoid retrying the same MFT when several enum combinations list it.
    // (2026-12-31: this GUID's tail was mistyped 6fef03 for 6face3, so every candidate on a
    // real Terminal read back "(unnamed)" through both GetString and GetAllocatedString —
    // the attribute was never absent, the key was wrong. Value verified against mftransform.h.)
    private static readonly Guid MftFriendlyName = new("314ffbae-5b41-4c95-9c19-4e7d586face3");

    // MFT_TRANSFORM_CLSID_ATTRIBUTE: the transform's CLSID, the fallback identity when a
    // candidate carries no friendly name (mftransform.h).
    private static readonly Guid MftTransformClsid = new("6821c42b-65a4-4e82-99bc-9a88205ecd0c");

    /// <summary>
    /// Hardware-MFT activation with enumeration fallbacks and per-candidate attempts
    /// (2026-12-31: a Terminal with a GPU enumerated ZERO hardware H.264 decoders under
    /// Hardware|Sortandfilter + input-type filter, and the log held only the bare
    /// "No matching Media Foundation transform was found." — no counts, no other combinations
    /// tried, and even a non-zero enumeration used to give up after the first candidate).
    ///
    /// Each attempt's MFTEnumEx count is recorded. Candidates from an attempt are ordered with
    /// the preferred adapter's transform first (same reasoning as
    /// <see cref="ActivateFirstTransform(Guid, EnumFlag, RegisterTypeInfo, RegisterTypeInfo, long?)"/>),
    /// then tried one by one: activation or <paramref name="configure"/> failing on one
    /// candidate moves to the next instead of abandoning the hardware path. A candidate whose
    /// friendly name already failed under an earlier combination is not retried.
    /// <paramref name="configure"/> owns the transform on success; on failure it must clean up
    /// anything else it allocated and rethrow — this method disposes the transform itself.
    /// When everything fails, the thrown message keeps the historical prefix and appends every
    /// attempt's count and every candidate failure, so HardwareUnavailableReason in the cast
    /// logs says what was actually tried.
    /// </summary>
    public static T ActivateTransformWithFallbacks<T>(
        Guid category,
        IReadOnlyList<TransformEnumAttempt> attempts,
        long? preferredAdapterLuid,
        Func<IMFTransform, T> configure)
    {
        var diagnostics = new List<string>();
        var failedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var attempt in attempts)
        {
            MediaFactory.MFTEnumEx(category, (uint)attempt.Flags, attempt.InputType, attempt.OutputType,
                out var arrayPointer, out var count);
            diagnostics.Add($"{attempt.Label} count={count}");
            if (count == 0 || arrayPointer == IntPtr.Zero) continue;

            var activations = new List<IMFActivate>((int)count);
            try
            {
                for (var index = 0; index < count; index++)
                {
                    var activationPointer = Marshal.ReadIntPtr(arrayPointer, checked((int)index * IntPtr.Size));
                    activations.Add(new IMFActivate(activationPointer));
                }

                // Preferred adapter first, enumeration order otherwise (stable).
                var ordered = activations
                    .Select((activation, index) => (activation, index, isPreferred: IsPreferredAdapter(activation, preferredAdapterLuid)))
                    .OrderByDescending(candidate => candidate.isPreferred)
                    .ThenBy(candidate => candidate.index);

                foreach (var (activation, _, _) in ordered)
                {
                    string name = FriendlyName(activation);
                    // Unnamed candidates cannot be told apart, so they are never deduped.
                    if (!name.StartsWith("(unnamed", StringComparison.Ordinal) && failedNames.Contains(name))
                    {
                        // Recorded, not silent: 2027-01-02 an enumeration counted 4 candidates
                        // but the diagnostic named only 2 (each AMD MFT registered twice),
                        // which read as missing candidates rather than deduped ones.
                        diagnostics.Add($"candidate '{name}' skipped (same name already failed)");
                        continue;
                    }

                    IMFTransform transform;
                    try
                    {
                        transform = activation.ActivateObject<IMFTransform>();
                    }
                    catch (Exception ex)
                    {
                        failedNames.Add(name);
                        diagnostics.Add($"candidate '{name}' activate failed: {FormatFailure(ex)}");
                        continue;
                    }

                    try
                    {
                        return configure(transform);
                    }
                    catch (Exception ex)
                    {
                        failedNames.Add(name);
                        diagnostics.Add($"candidate '{name}' configure failed: {FormatFailure(ex)}");
                        try { transform.Dispose(); } catch (Exception) { }
                    }
                }
            }
            finally
            {
                foreach (var activation in activations) activation.Dispose();
                Marshal.FreeCoTaskMem(arrayPointer);
            }
        }

        throw new InvalidOperationException(
            "No matching Media Foundation transform was found. Attempts: " + string.Join("; ", diagnostics));
    }

    private static bool IsPreferredAdapter(IMFActivate activation, long? preferredAdapterLuid)
    {
        if (preferredAdapterLuid is not { } wanted) return false;
        try { return unchecked((long)activation.GetUInt64(MftEnumAdapterLuid)) == wanted; }
        catch (Exception) { return false; } // no adapter recorded (software MFT, older driver)
    }

    private static string FriendlyName(IMFActivate activation)
    {
        // The friendly name lives on the activation object MFTEnumEx returns (not on the
        // activated transform's own attribute store). GetString first, GetAllocatedString as
        // fallback. When neither yields a name, the CLSID still identifies the candidate —
        // and, unlike the "(unnamed" labels below, dedupes across enum combinations — and
        // failing that the adapter LUID at least tells candidates apart in the diagnostic.
        try
        {
            string name = activation.GetString(MftFriendlyName);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch (Exception) { }
        try
        {
            string? name = activation.GetAllocatedString(MftFriendlyName);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch (Exception) { }
        try
        {
            Guid clsid = activation.GetGUID(MftTransformClsid);
            if (clsid != Guid.Empty) return $"clsid:{{{clsid}}}";
        }
        catch (Exception) { }
        try { return $"(unnamed adapter=0x{activation.GetUInt64(MftEnumAdapterLuid):X})"; }
        catch (Exception) { return "(unnamed)"; }
    }

    private static string FormatFailure(Exception ex) =>
        $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}";

    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");

    /// <summary>Sets MF_TRANSFORM_ASYNC_UNLOCK when the transform has an attribute store. Synchronous
    /// transforms may have none: the Microsoft AAC encoder returns E_NOTIMPL from GetAttributes (verified on
    /// Windows 10 19045), which used to make its constructor — and with it every cast's audio — fail.</summary>
    public static void UnlockAsyncIfSupported(IMFTransform transform)
    {
        IMFAttributes attributes;
        try
        {
            attributes = transform.Attributes;
        }
        catch (Exception ex) when (ex.HResult == E_NOTIMPL)
        {
            return; // synchronous transform without attributes: nothing to unlock
        }
        using (attributes) attributes.Set(MF_TRANSFORM_ASYNC_UNLOCK, 1u);
    }

    /// <summary>Whether <paramref name="transform"/> allocates its own output samples
    /// (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES or CAN_PROVIDE_SAMPLES). When it does not, the caller must
    /// pass a sample to ProcessOutput — calling with none fails every time (audit A-6).</summary>
    public static bool ProvidesOutputSamples(IMFTransform transform, int streamId = 0)
    {
        var info = transform.GetOutputStreamInfo(streamId);
        const int canProvideSamples = 0x200; // MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES
        return (info.Flags & ((int)OutputStreamInfoFlags.OutputStreamProvidesSamples | canProvideSamples)) != 0;
    }

    /// <summary>Pulls one output sample from a synchronous transform. Returns
    /// <see cref="TransformOutput.NeedMoreInput"/> for MF_E_TRANSFORM_NEED_MORE_INPUT (the normal "nothing
    /// ready" result) and <see cref="TransformOutput.StreamChanged"/> when the output type must be set
    /// again; any other failure throws — it used to be read as "nothing ready" too, so a transform that
    /// failed every call produced silence with no error anywhere (audit A-6).</summary>
    public static TransformOutput ProcessOneOutput(IMFTransform transform, bool providesSamples, out IMFSample? sample, int streamId = 0)
    {
        sample = null;
        IMFSample? own = providesSamples ? null : CreateOutputSample(transform, streamId);
        var buffer = new OutputDataBuffer { StreamID = streamId, Sample = own };
        var result = transform.ProcessOutput(ProcessOutputFlags.None, 1, ref buffer, out _);
        if (result.Failure)
        {
            own?.Dispose();
            if (result.Code == MF_E_TRANSFORM_NEED_MORE_INPUT) return TransformOutput.NeedMoreInput;
            if (result.Code == MF_E_TRANSFORM_STREAM_CHANGE) return TransformOutput.StreamChanged;
            throw new COMException($"IMFTransform.ProcessOutput 失败（0x{result.Code:X8}）", result.Code);
        }
        sample = own ?? buffer.Sample;
        return sample == null ? TransformOutput.NeedMoreInput : TransformOutput.Sample;
    }

    private static IMFSample CreateOutputSample(IMFTransform transform, int streamId)
    {
        var info = transform.GetOutputStreamInfo(streamId);
        var mediaBuffer = info.Alignment > 0
            ? MediaFactory.MFCreateAlignedMemoryBuffer(info.Size, info.Alignment)
            : MediaFactory.MFCreateMemoryBuffer(info.Size);
        var sample = MediaFactory.MFCreateSample();
        using (mediaBuffer) sample.AddBuffer(mediaBuffer);
        return sample;
    }

    /// <summary>Copies a sample's data out as a byte array.</summary>
    public static byte[] CopySampleData(IMFSample sample)
    {
        using var contiguous = sample.ConvertToContiguousBuffer();
        contiguous.Lock(out var data, out _, out var currentLength);
        try
        {
            var bytes = new byte[currentLength];
            Marshal.Copy(data, bytes, 0, currentLength);
            return bytes;
        }
        finally
        {
            contiguous.Unlock();
        }
    }
}

public enum TransformOutput
{
    Sample,
    NeedMoreInput,
    StreamChanged,
}
