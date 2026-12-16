using Vortice.MediaFoundation;
using static EveryStage.Rendering.Decode.WellKnownGuids;

namespace EveryStage.Rendering.Decode;

/// <summary>
/// Import-time decode probe (2026-12-16): actually opens a video file with Media Foundation
/// and negotiates the same NV12 output the playback pipeline needs, without a GPU device.
/// Replaces the extension-only transcode guess as the authority — a .mkv holding H.264
/// passes, an .mp4 holding 10-bit HEVC fails, and either way the operator learns it at
/// import instead of at show time. Runs on a background thread; never throws.
/// </summary>
public static class VideoDecodeProbe
{
    /// <summary>Ok=true when the file opens and its video stream negotiates to NV12.
    /// Otherwise Reason says what is wrong in operator words, codec named when readable.</summary>
    public static (bool Ok, string? Reason) Probe(string path)
    {
        try
        {
            MediaFactory.MFStartup().CheckError();
        }
        catch (Exception ex)
        {
            return (false, "无法启动媒体探测：" + ex.Message);
        }
        IMFSourceReader? reader = null;
        try
        {
            try
            {
                using var attributes = MediaFactory.MFCreateAttributes(1);
                attributes.Set(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1u);
                reader = MediaFactory.MFCreateSourceReaderFromURL(path, attributes);
            }
            catch (Exception ex)
            {
                return (false, "无法打开媒体文件（容器不受支持或文件损坏）：" + ex.Message);
            }
            string? codec = MediaReaderInfo.TryDescribeNativeFormat(reader, SourceReaderIndex.FirstVideoStream);
            try
            {
                using var videoType = MediaFactory.MFCreateMediaType();
                videoType.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                videoType.Set(MF_MT_SUBTYPE, MFVideoFormat_NV12);
                reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, videoType);
            }
            catch (Exception ex)
            {
                return (false, codec == null
                    ? "文件中没有可解码的视频流，请转码为 MP4（H.264 + AAC）"
                    : $"视频编码 {codec} 无法解码（系统缺少对应解码器、编码不受支持或为 10 位色深），请转码为 8 位 MP4（H.264 + AAC）：{ex.Message}");
            }
            return (true, null);
        }
        finally
        {
            reader?.Dispose();
            try { MediaFactory.MFShutdown(); } catch (Exception) { }
        }
    }
}
