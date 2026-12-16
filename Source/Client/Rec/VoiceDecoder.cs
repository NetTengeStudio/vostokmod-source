using Barotrauma.Networking;

namespace Vostok.Rec {
    internal static class VoiceDecoder {
        internal delegate int DecodePacket(byte[] data, int offset, int length, short[] pcm, int pcmOffset, int frameSize, bool decodeFec = false);

        public static DecodePacket Create() => VoipConfig.CreateDecoder().Decode;
    }
}
