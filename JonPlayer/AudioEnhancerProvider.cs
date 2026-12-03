using System;
using NAudio.Wave;
using NAudio.Dsp;

namespace JonPlayer
{
    public class AudioEnhancerProvider : ISampleProvider
    {
        public const int EnhancementOff = 0;
        public const int EnhancementNormal = 1;
        public const int EnhancementMax = 2;

        private readonly ISampleProvider _source;
        private readonly BiQuadFilter[] _subBassBoostFilters;
        private readonly BiQuadFilter[] _mudCutFilters;
        private readonly BiQuadFilter[] _boxCutFilters;
        private readonly BiQuadFilter[] _presenceCutFilters;
        private readonly BiQuadFilter[] _maxBassBoostFilters;
        private readonly BiQuadFilter[] _midLiftFilters;
        private readonly int _channels;

        private const float OutputTrim = 0.95f;
        private const float NormalMakeupGain = 1.32f;
        private const float MaxMakeupGain = 1.42f;

        public int EnhancementLevel { get; set; } = EnhancementNormal;

        public bool IsEnhancerEnabled
        {
            get => EnhancementLevel > EnhancementOff;
            set => EnhancementLevel = value
                ? (EnhancementLevel == EnhancementOff ? EnhancementNormal : EnhancementLevel)
                : EnhancementOff;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public AudioEnhancerProvider(ISampleProvider source)
        {
            _source = source;
            _channels = Math.Max(1, _source.WaveFormat.Channels);
            int sampleRate = _source.WaveFormat.SampleRate;

            _subBassBoostFilters = new BiQuadFilter[_channels];
            _mudCutFilters = new BiQuadFilter[_channels];
            _boxCutFilters = new BiQuadFilter[_channels];
            _presenceCutFilters = new BiQuadFilter[_channels];
            _maxBassBoostFilters = new BiQuadFilter[_channels];
            _midLiftFilters = new BiQuadFilter[_channels];

            for (int i = 0; i < _channels; i++)
            {
                _subBassBoostFilters[i] = BiQuadFilter.LowShelf(sampleRate, 76, 0.78f, 6.8f);
                _mudCutFilters[i] = BiQuadFilter.PeakingEQ(sampleRate, 185, 0.95f, -6.0f);
                _boxCutFilters[i] = BiQuadFilter.PeakingEQ(sampleRate, 380, 0.82f, -3.8f);
                _presenceCutFilters[i] = BiQuadFilter.PeakingEQ(sampleRate, 3400, 0.70f, -2.2f);
                _maxBassBoostFilters[i] = BiQuadFilter.LowShelf(sampleRate, 63, 0.72f, 4.8f);
                _midLiftFilters[i] = BiQuadFilter.PeakingEQ(sampleRate, 1050, 0.90f, 1.8f);
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int samplesRead = _source.Read(buffer, offset, count);

            if (EnhancementLevel <= EnhancementOff || samplesRead <= 0)
                return samplesRead;

            for (int i = 0; i < samplesRead; i++)
            {
                int channel = i % _channels;
                float sample = buffer[offset + i];

                if (float.IsNaN(sample) || float.IsInfinity(sample))
                    sample = 0;

                sample = Math.Clamp(sample, -8.0f, 8.0f);

                sample = _subBassBoostFilters[channel].Transform(sample);
                sample = _mudCutFilters[channel].Transform(sample);
                sample = _boxCutFilters[channel].Transform(sample);
                sample = _presenceCutFilters[channel].Transform(sample);

                if (EnhancementLevel >= EnhancementMax)
                {
                    sample = _maxBassBoostFilters[channel].Transform(sample);
                    sample = _midLiftFilters[channel].Transform(sample);
                    sample *= MaxMakeupGain * OutputTrim;
                }
                else
                {
                    sample *= NormalMakeupGain * OutputTrim;
                }

                buffer[offset + i] = SoftLimiter(sample);
            }

            return samplesRead;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static float SoftLimiter(float x)
        {
            // 투명한(Transparent) 소프트 리미터: 
            // - 0.95 이하의 신호는 100% 선형(Linear)으로 유지하여 원래의 펀치감을 그대로 보존
            // - 0.95 이상의 극한 피크 신호만 0.99를 넘지 않도록 부드럽게 눌러서 클리핑 방지
            float absX = Math.Abs(x);
            if (absX <= 0.95f) return x;
            
            float excess = absX - 0.95f;
            float soft = 0.95f + 0.04f * (float)Math.Tanh(excess / 0.04f);
            return x < 0 ? -soft : soft;
        }
    }
}
