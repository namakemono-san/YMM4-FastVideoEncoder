using Vortice.Direct3D11;

namespace YMM4FastVideoEncoder.Core.Encoding;

internal interface IVideoEncoderSession : IDisposable
{
    EncoderBackend Backend { get; }

    void EncodeGpuTexture(ID3D11Texture2D texture, bool reusePreviousInput);

    void EncodeDuplicateFrame();

    void EncodeBgraBuffer(byte[] bgraPixels, int stride, bool reusePreviousInput);

    void WriteAudio(float[] samples);

    void FinalizeOutput();
}
