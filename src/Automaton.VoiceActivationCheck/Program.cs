using Automaton.Core.Voice;

var failures = new List<string>();

ExpectMatch("hello tal", string.Empty);
ExpectMatch("Um, HELLO, Tal!", string.Empty);
ExpectMatch("Hello Tal check the latest worker", "check the latest worker");
ExpectNoMatch("hello pal");
ExpectNoMatch("Tal says hello");

if (VoiceActivationDefaults.NormalizeWakePhrase(null) != "Hello Tal" ||
    VoiceActivationDefaults.NormalizeWakePhrase("   ") != "Hello Tal")
{
    failures.Add("configuration: empty wake phrase did not restore the exact default");
}

var customPhrase = VoiceActivationDefaults.NormalizeWakePhrase("  Hey,   Automaton!  ");
if (customPhrase != "Hey Automaton" ||
    !WakePhraseMatcher.TryMatch("Okay, HEY AUTOMATON begin", customPhrase, out var customMatch) ||
    customMatch?.Remainder != "begin")
{
    failures.Add("configuration: normalized custom wake phrase did not match");
}

var options = new VoiceUtteranceEndpointOptions
{
    SpeechRmsThreshold = 500,
    WaitForSpeechMs = 500,
    SilenceAfterSpeechMs = 300,
    MaximumUtteranceMs = 2000
};

var noSpeech = new VoiceUtteranceEndpointDetector(options);
if (Feed(noSpeech, amplitude: 0, milliseconds: 500) != VoiceUtteranceEndReason.NoSpeech)
{
    failures.Add("endpoint: silence did not end with NoSpeech");
}

var spoken = new VoiceUtteranceEndpointDetector(options);
if (Feed(spoken, amplitude: 2000, milliseconds: 200) != null ||
    Feed(spoken, amplitude: 0, milliseconds: 300) != VoiceUtteranceEndReason.SilenceAfterSpeech)
{
    failures.Add("endpoint: speech followed by silence was not detected");
}

if (failures.Count == 0)
{
    Console.WriteLine("PASS: wake phrase matching and utterance endpointing checks passed.");
    return 0;
}

foreach (var failure in failures)
{
    Console.WriteLine($"FAIL: {failure}");
}
return 1;

void ExpectMatch(string transcript, string expectedRemainder)
{
    if (!WakePhraseMatcher.TryMatch(transcript, VoiceActivationDefaults.WakePhrase, out var match) ||
        match?.Remainder != expectedRemainder)
    {
        failures.Add($"matcher: expected '{transcript}' with remainder '{expectedRemainder}' to match");
    }
}

void ExpectNoMatch(string transcript)
{
    if (WakePhraseMatcher.TryMatch(transcript, VoiceActivationDefaults.WakePhrase, out _))
    {
        failures.Add($"matcher: unexpected match for '{transcript}'");
    }
}

VoiceUtteranceEndReason? Feed(VoiceUtteranceEndpointDetector detector, short amplitude, int milliseconds)
{
    const int sampleRate = 16000;
    const int chunkMs = 100;
    var samples = sampleRate * chunkMs / 1000;
    var bytes = new byte[samples * 2];
    for (var sample = 0; sample < samples; sample++)
    {
        bytes[sample * 2] = (byte)(amplitude & 0xff);
        bytes[sample * 2 + 1] = (byte)((amplitude >> 8) & 0xff);
    }

    VoiceUtteranceEndReason? result = null;
    for (var elapsed = 0; elapsed < milliseconds && result == null; elapsed += chunkMs)
    {
        result = detector.ObservePcm16(bytes, bytes.Length, sampleRate);
    }
    return result;
}
