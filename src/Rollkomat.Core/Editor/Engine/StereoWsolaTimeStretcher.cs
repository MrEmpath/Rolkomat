namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Pure C# real-time stereo-coherent WSOLA (Waveform Similarity Overlap-Add) time-stretcher
/// supporting <c>0.25x–4.0x</c> tempo scaling with preserved pitch and zero extra native DLL dependencies.
/// Uses a periodic Hann window at 50% overlap (exact COLA unity reconstruction) and linked L+R mono
/// cross-correlation so left and right channels always share identical splice offsets (no stereo phase drift).
/// </summary>
public sealed class StereoWsolaTimeStretcher
{
    public const int Channels = 2;

    private readonly int _sampleRate;
    private readonly int _windowSize;
    private readonly int _hopSize;
    private readonly int _searchDelta;
    private readonly float[] _hannWindow;
    private readonly float[] _overlapTailStereo;

    private float[] _inputBuffer;
    private long _inputBaseFrame;
    private int _inputFrameCount;

    private float[] _outputBuffer;
    private int _outputReadFrame;
    private int _outputFrameCount;

    private double _tempo = 1.0;
    private double _nextAnalysisPos;
    private long _naturalContinuationFrame;
    private bool _isFirstFrame = true;

    public StereoWsolaTimeStretcher(int sampleRate)
    {
        _sampleRate = sampleRate is >= 8000 and <= 192000 ? sampleRate : 48000;
        // 30 ms analysis window (15 ms hop) cleanly spans down to ~66 Hz fundamental pitch periods.
        _hopSize = Math.Clamp((int)Math.Round(_sampleRate * 0.015), 256, 1024);
        _windowSize = _hopSize * 2;
        _searchDelta = Math.Clamp((int)Math.Round(_sampleRate * 0.012), 64, _hopSize);

        _hannWindow = new float[_windowSize];
        for (int i = 0; i < _windowSize; i++)
        {
            _hannWindow[i] = 0.5f * (1.0f - MathF.Cos((2.0f * MathF.PI * i) / _windowSize));
        }

        _overlapTailStereo = new float[_hopSize * Channels];
        _inputBuffer = new float[_windowSize * 8 * Channels];
        _outputBuffer = new float[_windowSize * 4 * Channels];
    }

    public int SampleRate => _sampleRate;
    public int WindowSizeFrames => _windowSize;
    public int HopSizeFrames => _hopSize;
    public double Tempo => _tempo;

    /// <summary>
    /// Number of stretched stereo output frames immediately ready to read.
    /// </summary>
    public int AvailableOutputFrames => _outputFrameCount;

    /// <summary>
    /// Logical source frame index currently targeted by the next WSOLA synthesis hop.
    /// </summary>
    public double ExpectedSourceFrame => _nextAnalysisPos;

    /// <summary>
    /// Source timestamp (in seconds) where the stretcher expects the next pushed PCM frame to begin.
    /// </summary>
    public double SourceFeedCursorSeconds { get; set; } = double.NegativeInfinity;

    /// <summary>
    /// Exact source timestamp (in seconds) aligned to the next output sample to be read,
    /// enabling drift-free seek discontinuity detection across any tempo in <c>0.25x–4.0x</c>.
    /// </summary>
    public double CurrentReadSourceSeconds { get; private set; } = double.NegativeInfinity;

    /// <summary>
    /// Updates playback tempo (<c>0.25x–4.0x</c>) smoothly without clearing overlap state,
    /// allowing glitch-free live Speed slider dragging during playback.
    /// </summary>
    public void SetTempo(double tempo)
    {
        _tempo = double.IsFinite(tempo) ? Math.Clamp(tempo, 0.25, 4.0) : 1.0;
    }

    /// <summary>
    /// Clears buffered audio and overlap history (called on timeline seek, discontinuity, or clip restart).
    /// </summary>
    public void Reset(double sourceCursorSeconds = double.NegativeInfinity)
    {
        _inputBaseFrame = 0;
        _inputFrameCount = 0;
        _outputReadFrame = 0;
        _outputFrameCount = 0;
        _nextAnalysisPos = 0.0;
        _naturalContinuationFrame = 0;
        _isFirstFrame = true;
        SourceFeedCursorSeconds = sourceCursorSeconds;
        CurrentReadSourceSeconds = sourceCursorSeconds;
        Array.Clear(_overlapTailStereo, 0, _overlapTailStereo.Length);
    }

    /// <summary>
    /// Appends interleaved stereo float32 source PCM frames and synthesizes all ready WSOLA output hops.
    /// </summary>
    public void PushSourceFrames(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        if (frameCount <= 0 || interleavedStereo.Length < frameCount * Channels)
        {
            return;
        }

        EnsureInputCapacity(_inputFrameCount + frameCount);
        interleavedStereo[..(frameCount * Channels)]
            .CopyTo(_inputBuffer.AsSpan(_inputFrameCount * Channels, frameCount * Channels));
        _inputFrameCount += frameCount;

        if (double.IsFinite(SourceFeedCursorSeconds))
        {
            SourceFeedCursorSeconds += frameCount / (double)_sampleRate;
        }

        ProcessAvailableHops();
    }

    /// <summary>
    /// Flushes remaining buffered audio at source EOF by zero-padding final windows cleanly.
    /// </summary>
    public void FlushEndOfStream()
    {
        if (_inputFrameCount == 0 && _isFirstFrame)
        {
            return;
        }

        int padFrames = _windowSize + _searchDelta;
        EnsureInputCapacity(_inputFrameCount + padFrames);
        Array.Clear(_inputBuffer, _inputFrameCount * Channels, padFrames * Channels);
        _inputFrameCount += padFrames;

        // Synthesize up to one final hop past real data so the Hann tail decays smoothly to silence.
        ProcessAvailableHops();
    }

    /// <summary>
    /// Reads up to <paramref name="requestedFrames"/> stretched stereo frames into <paramref name="destination"/>.
    /// </summary>
    public int ReadOutputFrames(float[] destination, int requestedFrames)
    {
        if (requestedFrames <= 0 || _outputFrameCount <= 0 || destination.Length < requestedFrames * Channels)
        {
            return 0;
        }

        int toCopy = Math.Min(requestedFrames, _outputFrameCount);
        Array.Copy(
            _outputBuffer,
            _outputReadFrame * Channels,
            destination,
            0,
            toCopy * Channels);

        _outputReadFrame += toCopy;
        _outputFrameCount -= toCopy;
        if (_outputFrameCount == 0)
        {
            _outputReadFrame = 0;
        }

        if (double.IsFinite(CurrentReadSourceSeconds))
        {
            CurrentReadSourceSeconds += (toCopy / (double)_sampleRate) * _tempo;
        }

        return toCopy;
    }

    /// <summary>
    /// Computes how many additional source frames are needed so at least one more synthesis hop can execute.
    /// </summary>
    public int EstimateNeededSourceFrames(int desiredOutputFrames)
    {
        int missingOut = Math.Max(0, desiredOutputFrames - _outputFrameCount);
        if (missingOut == 0)
        {
            return 0;
        }

        int hopsNeeded = (missingOut + _hopSize - 1) / _hopSize;
        long targetEndFrame = (long)Math.Ceiling(_nextAnalysisPos + (hopsNeeded * _hopSize * _tempo)) + _searchDelta + _windowSize;
        long currentEndFrame = _inputBaseFrame + _inputFrameCount;
        return (int)Math.Clamp(targetEndFrame - currentEndFrame, _hopSize, _sampleRate * 2);
    }

    /// <summary>
    /// Pure batch convenience helper for deterministic offline verification and unit tests.
    /// </summary>
    public static float[] ProcessBatch(float[] sourceInterleavedStereo, int sampleRate, double tempo)
    {
        ArgumentNullException.ThrowIfNull(sourceInterleavedStereo);
        int sourceFrames = sourceInterleavedStereo.Length / Channels;
        if (sourceFrames == 0)
        {
            return Array.Empty<float>();
        }

        double clampedTempo = double.IsFinite(tempo) ? Math.Clamp(tempo, 0.25, 4.0) : 1.0;
        var stretcher = new StereoWsolaTimeStretcher(sampleRate);
        stretcher.SetTempo(clampedTempo);

        int expectedOutFrames = Math.Max(1, (int)Math.Round(sourceFrames / clampedTempo));
        var output = new List<float>(expectedOutFrames * Channels);
        var chunkOut = new float[4096 * Channels];

        int offsetFrames = 0;
        const int feedStep = 1024;
        while (offsetFrames < sourceFrames)
        {
            int count = Math.Min(feedStep, sourceFrames - offsetFrames);
            stretcher.PushSourceFrames(
                sourceInterleavedStereo.AsSpan(offsetFrames * Channels, count * Channels),
                count);
            offsetFrames += count;

            DrainOutput(stretcher, chunkOut, output);
        }

        stretcher.FlushEndOfStream();
        DrainOutput(stretcher, chunkOut, output);

        int finalSamples = Math.Min(output.Count, expectedOutFrames * Channels);
        return output.GetRange(0, finalSamples).ToArray();
    }

    private static void DrainOutput(StereoWsolaTimeStretcher stretcher, float[] scratch, List<float> sink)
    {
        while (stretcher.AvailableOutputFrames > 0)
        {
            int read = stretcher.ReadOutputFrames(scratch, scratch.Length / Channels);
            if (read <= 0)
            {
                break;
            }

            for (int i = 0; i < read * Channels; i++)
            {
                sink.Add(scratch[i]);
            }
        }
    }

    private void ProcessAvailableHops()
    {
        int guard = 0;
        while (guard++ < 512)
        {
            long availableEnd = _inputBaseFrame + _inputFrameCount;

            if (_isFirstFrame)
            {
                if (availableEnd < _inputBaseFrame + _windowSize)
                {
                    break;
                }

                EmitOutputFramesFromDirectInput(0, _hopSize);
                SaveWindowedSecondHalf(0);
                _naturalContinuationFrame = _inputBaseFrame + _hopSize;
                _nextAnalysisPos = _inputBaseFrame + (_hopSize * _tempo);
                _isFirstFrame = false;
                continue;
            }

            long nominalTarget = (long)Math.Round(_nextAnalysisPos);
            long minCandidate = Math.Max(_inputBaseFrame, nominalTarget - _searchDelta);
            long maxCandidate = Math.Max(minCandidate, nominalTarget + _searchDelta);

            long neededEnd = Math.Max(_naturalContinuationFrame + _hopSize, maxCandidate + _windowSize);
            if (availableEnd < neededEnd)
            {
                break;
            }

            long chosenStart;
            if (Math.Abs(_tempo - 1.0) < 0.0005 &&
                _naturalContinuationFrame >= _inputBaseFrame &&
                _naturalContinuationFrame + _windowSize <= availableEnd)
            {
                chosenStart = _naturalContinuationFrame;
            }
            else
            {
                chosenStart = FindBestCorrelatedStart(minCandidate, maxCandidate, nominalTarget);
            }

            int relStart = (int)(chosenStart - _inputBaseFrame);
            OverlapAddFirstHalfToOutput(relStart);
            SaveWindowedSecondHalf(relStart);

            _naturalContinuationFrame = chosenStart + _hopSize;
            _nextAnalysisPos += _hopSize * _tempo;

            CompactInputBufferIfNeeded();
        }
    }

    private long FindBestCorrelatedStart(long minCandidate, long maxCandidate, long nominalTarget)
    {
        if (_naturalContinuationFrame < _inputBaseFrame ||
            _naturalContinuationFrame + _hopSize > _inputBaseFrame + _inputFrameCount)
        {
            return Math.Clamp(nominalTarget, minCandidate, maxCandidate);
        }

        int templateRel = (int)(_naturalContinuationFrame - _inputBaseFrame);
        int minRel = (int)(minCandidate - _inputBaseFrame);
        int maxRel = (int)(maxCandidate - _inputBaseFrame);

        // Coarse-to-fine linked stereo (L+R) normalized cross-correlation for low CPU overhead.
        const int coarseSampleStep = 4;
        const int coarseLagStep = 4;

        double templateEnergy = ComputeTemplateEnergy(templateRel, coarseSampleStep);
        if (templateEnergy < 1e-8)
        {
            // Quiet/silent region: stay at exact nominal target to avoid chasing floor noise.
            return Math.Clamp(nominalTarget, minCandidate, maxCandidate);
        }

        int bestCoarseRel = Math.Clamp((int)(nominalTarget - _inputBaseFrame), minRel, maxRel);
        double bestCoarseScore = double.NegativeInfinity;

        for (int cand = minRel; cand <= maxRel; cand += coarseLagStep)
        {
            double score = ComputeNormalizedCorrelation(templateRel, cand, templateEnergy, coarseSampleStep);
            if (score > bestCoarseScore)
            {
                bestCoarseScore = score;
                bestCoarseRel = cand;
            }
        }

        // Fine refinement around the winning coarse offset.
        const int fineSampleStep = 2;
        double fineTemplateEnergy = ComputeTemplateEnergy(templateRel, fineSampleStep);
        int fineMin = Math.Max(minRel, bestCoarseRel - coarseLagStep);
        int fineMax = Math.Min(maxRel, bestCoarseRel + coarseLagStep);
        int bestRel = bestCoarseRel;
        double bestScore = double.NegativeInfinity;

        for (int cand = fineMin; cand <= fineMax; cand++)
        {
            double score = ComputeNormalizedCorrelation(templateRel, cand, fineTemplateEnergy, fineSampleStep);
            if (score > bestScore)
            {
                bestScore = score;
                bestRel = cand;
            }
        }

        return _inputBaseFrame + bestRel;
    }

    private double ComputeTemplateEnergy(int templateRel, int step)
    {
        double energy = 0.0;
        for (int k = 0; k < _hopSize; k += step)
        {
            int idx = (templateRel + k) * Channels;
            double mono = _inputBuffer[idx] + _inputBuffer[idx + 1];
            energy += mono * mono;
        }

        return energy;
    }

    private double ComputeNormalizedCorrelation(int templateRel, int candidateRel, double templateEnergy, int step)
    {
        double dot = 0.0;
        double candEnergy = 0.0;

        for (int k = 0; k < _hopSize; k += step)
        {
            int tIdx = (templateRel + k) * Channels;
            int cIdx = (candidateRel + k) * Channels;

            double tMono = _inputBuffer[tIdx] + _inputBuffer[tIdx + 1];
            double cMono = _inputBuffer[cIdx] + _inputBuffer[cIdx + 1];
            dot += tMono * cMono;
            candEnergy += cMono * cMono;
        }

        double denom = Math.Sqrt(templateEnergy * candEnergy) + 1e-10;
        return dot / denom;
    }

    private void EmitOutputFramesFromDirectInput(int inputRelFrame, int frameCount)
    {
        EnsureOutputCapacity(frameCount);
        int writeFrame = _outputReadFrame + _outputFrameCount;
        Array.Copy(
            _inputBuffer,
            inputRelFrame * Channels,
            _outputBuffer,
            writeFrame * Channels,
            frameCount * Channels);
        _outputFrameCount += frameCount;
    }

    private void OverlapAddFirstHalfToOutput(int inputRelFrame)
    {
        EnsureOutputCapacity(_hopSize);
        int writeFrame = _outputReadFrame + _outputFrameCount;

        for (int k = 0; k < _hopSize; k++)
        {
            float w = _hannWindow[k];
            int srcIdx = (inputRelFrame + k) * Channels;
            int tailIdx = k * Channels;
            int outIdx = (writeFrame + k) * Channels;

            _outputBuffer[outIdx] = _overlapTailStereo[tailIdx] + (_inputBuffer[srcIdx] * w);
            _outputBuffer[outIdx + 1] = _overlapTailStereo[tailIdx + 1] + (_inputBuffer[srcIdx + 1] * w);
        }

        _outputFrameCount += _hopSize;
    }

    private void SaveWindowedSecondHalf(int inputRelFrame)
    {
        for (int k = 0; k < _hopSize; k++)
        {
            float w = _hannWindow[_hopSize + k];
            int srcIdx = (inputRelFrame + _hopSize + k) * Channels;
            int tailIdx = k * Channels;

            _overlapTailStereo[tailIdx] = _inputBuffer[srcIdx] * w;
            _overlapTailStereo[tailIdx + 1] = _inputBuffer[srcIdx + 1] * w;
        }
    }

    private void CompactInputBufferIfNeeded()
    {
        long keepFrom = Math.Min(_naturalContinuationFrame, (long)Math.Floor(_nextAnalysisPos) - _searchDelta) - 16;
        long discardLong = keepFrom - _inputBaseFrame;
        if (discardLong <= _windowSize * 2)
        {
            return;
        }

        int discard = (int)Math.Min(discardLong, _inputFrameCount);
        int remaining = _inputFrameCount - discard;
        if (remaining > 0)
        {
            Array.Copy(_inputBuffer, discard * Channels, _inputBuffer, 0, remaining * Channels);
        }

        _inputBaseFrame += discard;
        _inputFrameCount = remaining;
    }

    private void EnsureInputCapacity(int requiredFrames)
    {
        int requiredFloats = requiredFrames * Channels;
        if (_inputBuffer.Length >= requiredFloats)
        {
            return;
        }

        int nextLength = Math.Max(requiredFloats, _inputBuffer.Length * 2);
        Array.Resize(ref _inputBuffer, nextLength);
    }

    private void EnsureOutputCapacity(int additionalFrames)
    {
        if (_outputReadFrame > 0 && _outputReadFrame + _outputFrameCount + additionalFrames > _outputBuffer.Length / Channels)
        {
            if (_outputFrameCount > 0)
            {
                Array.Copy(_outputBuffer, _outputReadFrame * Channels, _outputBuffer, 0, _outputFrameCount * Channels);
            }

            _outputReadFrame = 0;
        }

        int requiredFloats = (_outputReadFrame + _outputFrameCount + additionalFrames) * Channels;
        if (_outputBuffer.Length < requiredFloats)
        {
            int nextLength = Math.Max(requiredFloats, _outputBuffer.Length * 2);
            Array.Resize(ref _outputBuffer, nextLength);
        }
    }
}
