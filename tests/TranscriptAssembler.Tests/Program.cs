using LiveCaptionsTranscriber.utils;


static void AssertEqual(string expected, string actual, string name)
{
    if (!string.Equals(expected, actual, StringComparison.Ordinal))
        throw new InvalidOperationException(
            $"{name} failed.\nExpected: {expected}\nActual:   {actual}");
}

static void AssertTrue(bool value, string name)
{
    if (!value)
        throw new InvalidOperationException($"{name} failed.");
}

static void AudioMixerKeepsOnlyRecordedFrames()
{
    using var audio = new MemoryStream();
    var first = new AudioSegmentMixer(10);
    first.Add(9, new short[] { 99, 99, 10, 20, 20, 30 }, isMicrophone: false);
    first.Add(11, new short[] { 5, 7, 8, 9, 99, 99 }, isMicrophone: true);
    first.WriteThrough(audio, 13);

    var resumed = new AudioSegmentMixer(100);
    resumed.Add(101, new short[] { short.MaxValue, short.MinValue }, isMicrophone: false);
    resumed.Add(101, new short[] { 50, -50 }, isMicrophone: true);
    resumed.WriteThrough(audio, 102);

    audio.Position = 0;
    using var reader = new BinaryReader(audio);
    short[] expected = { 10, 20, 25, 37, 8, 9, 0, 0, short.MaxValue, short.MinValue };
    AssertTrue(audio.Length == expected.Length * sizeof(short), "audio length excludes paused interval");
    foreach (short sample in expected)
        AssertTrue(reader.ReadInt16() == sample, "overlapping stereo, silence, and clipping");

    var next = new AudioSegmentMixer(0);
    using var buffered = new MemoryStream();
    next.Add(0, new short[] { 1, 2, 3, 4 }, isMicrophone: false);
    next.WriteThrough(buffered, 1);
    next.Add(1, new short[] { 99, 99, 5, 6 }, isMicrophone: false);
    next.WriteThrough(buffered, 3);
    AssertTrue(buffered.ToArray().SequenceEqual(new byte[] { 1, 0, 2, 0, 3, 0, 4, 0, 5, 0, 6, 0 }),
        "overlapping packets from one endpoint are not mixed twice");
}

static void WheelScrollsOneLinePerDetentInEitherDirection()
{
    var wheel = new WheelLineAccumulator();
    AssertTrue(wheel.Add(120) == 1, "one upward detent");
    AssertTrue(wheel.Add(-120) == -1, "one downward detent");
    for (int i = 0; i < 19; i++)
        AssertTrue(wheel.Add(6) == 0, "partial motion does not scroll a line");
    AssertTrue(wheel.Add(6) == 1, "small deltas make one line in total");
    AssertTrue(wheel.Add(-180) == -1 && wheel.Add(-60) == -1, "partial motion preserved across events");
    AssertTrue(wheel.Add(90) == 0 && wheel.Add(-90) == 0, "opposite motion cancels");
    wheel.Add(114);
    wheel.Reset();
    AssertTrue(wheel.Add(6) == 0, "partial motion is cleared when input state changes");
}

static void TranscriptPositionsStayAtTheEditedFragment()
{
    const string beforeDeletion = "Before remove this. After";
    const string afterDeletion = "Before After";
    AssertTrue(TranscriptCorrectionService.MapChangedPosition(beforeDeletion, afterDeletion, 12) == 7,
        "a caret inside deleted content moves to the deletion point");
    AssertTrue(TranscriptCorrectionService.MapChangedPosition(beforeDeletion, afterDeletion, 22) == 9,
        "a character after the deletion keeps its relative position");
    AssertTrue(TranscriptCorrectionService.MapChangedPosition("First line", "First line\nNext line", 10) == 10,
        "appended captions keep the anchor at the original position");

    const string beforeReplaceAll = "Wrong term. wrong term again. Wrong term.";
    AssertTrue(TranscriptCorrectionService.MapReplacementPosition(beforeReplaceAll, "wrong term", "right", 18) == 12,
        "an anchor inside the second match is clamped to that replacement");
    AssertTrue(TranscriptCorrectionService.MapReplacementPosition(beforeReplaceAll, "wrong term", "right", 23) == 13,
        "an anchor after two matches follows both replacements");
}

static void EditedFrozenTextSurvivesResume()
{
    var document = new TranscriptSessionDocument();
    document.ApplySnapshot("Original first block.");
    document.FreezeActiveSegment();
    document.ReplaceFrozenDocument("Manually corrected first block.");
    document.ResumeWithBoundary(
        "========== CONTINUE 2026-11-24 09:30:28 ==========",
        "Ignored pause material.");
    document.ApplySnapshot("Ignored pause material. New second block.");

    AssertTrue(
        document.FullDocument.Contains("Manually corrected first block.", StringComparison.Ordinal),
        nameof(EditedFrozenTextSurvivesResume) + " corrected");
    AssertTrue(
        !document.FullDocument.Contains("Original first block.", StringComparison.Ordinal),
        nameof(EditedFrozenTextSurvivesResume) + " original removed");
    AssertTrue(
        document.FullDocument.Contains("New second block.", StringComparison.Ordinal),
        nameof(EditedFrozenTextSurvivesResume) + " appended");
}

static void EarlierBlocksRemainEditableAfterSeveralResumes()
{
    var document = new TranscriptSessionDocument();
    document.ApplySnapshot("First block.");
    document.FreezeActiveSegment();
    document.ResumeWithBoundary("========== CONTINUE ONE ==========", string.Empty);
    document.ApplySnapshot("Second block.");
    document.FreezeActiveSegment();
    document.ResumeWithBoundary("========== CONTINUE TWO ==========", string.Empty);
    document.ApplySnapshot("Third block.");
    document.FreezeActiveSegment();

    document.ReplaceFrozenDocument(
        document.FrozenDocument.Replace(
            "First block.",
            "Corrected first block.",
            StringComparison.Ordinal));

    AssertTrue(
        document.FullDocument.Contains("Corrected first block.", StringComparison.Ordinal),
        nameof(EarlierBlocksRemainEditableAfterSeveralResumes));
    AssertTrue(
        document.FullDocument.Contains("Second block.", StringComparison.Ordinal),
        nameof(EarlierBlocksRemainEditableAfterSeveralResumes) + " second");
    AssertTrue(
        document.FullDocument.Contains("Third block.", StringComparison.Ordinal),
        nameof(EarlierBlocksRemainEditableAfterSeveralResumes) + " third");
}

static void TemporaryPeriodsAreReplaced()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("Italy.");
    assembler.Apply("Italy from.");
    assembler.Apply("Italy from the first.");
    assembler.Apply("Italy from the first day you took office. Next.");
    assembler.Apply("Italy from the first day you took office. Next sentence.");
    var update = assembler.Apply(
        "Italy from the first day you took office. Next sentence. Third sentence.");

    AssertEqual(
        "Italy from the first day you took office. Next sentence. Third sentence.",
        update.FullText,
        nameof(TemporaryPeriodsAreReplaced));
    AssertEqual(string.Empty, update.NewlyCommittedText,
        nameof(TemporaryPeriodsAreReplaced) + " committed text");
}

static void RollingWindowKeepsDroppedHistory()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("One complete. Two complete. Three current.");
    var update = assembler.Apply("Two complete. Three current. Four current.");

    AssertEqual(
        "One complete. Two complete. Three current. Four current.",
        update.FullText,
        nameof(RollingWindowKeepsDroppedHistory));
    AssertEqual(
        "One complete.",
        update.NewlyCommittedText,
        nameof(RollingWindowKeepsDroppedHistory) + " committed text");
}

static void RepeatedLeadingWordDoesNotDropRolledSentence()
{
    const string cards =
        "Cards Optimizer puts your points in one place and shows you what they're worth.";
    const string compare =
        "And compare the best redemption options from airline miles to cash back to transfers " +
        "so you can make every point travel further.";
    const string upgrade =
        "And upgrade from uncertainty to first class. Download the app to get started.";

    var assembler = new TranscriptAssembler();
    assembler.Apply($"{cards} {compare} {upgrade}");
    assembler.Apply($"{compare} {upgrade} Hockey is back on ESPN.");
    var update = assembler.Apply(
        $"{upgrade} Hockey is back on ESPN. Welcome back to ABC News Live.");

    AssertTrue(
        update.FullText.Contains(compare, StringComparison.Ordinal),
        nameof(RepeatedLeadingWordDoesNotDropRolledSentence) + " retained");
    AssertTrue(
        update.FullText.IndexOf(compare, StringComparison.Ordinal) <
        update.FullText.IndexOf(upgrade, StringComparison.Ordinal),
        nameof(RepeatedLeadingWordDoesNotDropRolledSentence) + " order");
}

static void PreviousSentenceCanStillChange()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("One stable. Second draft. Third draft.");
    var update = assembler.Apply("One stable. Second corrected. Third draft.");

    AssertEqual(
        "One stable. Second corrected. Third draft.",
        update.FullText,
        nameof(PreviousSentenceCanStillChange));
    AssertTrue(!update.SafetyViolation, nameof(PreviousSentenceCanStillChange) + " safety");
}

static void VisibleSentencesStayMutable()
{
    var assembler = new TranscriptAssembler();
    var update = assembler.Apply("Mr. Smith arrived. Second sentence. Third sentence.");

    AssertEqual(string.Empty, update.NewlyCommittedText, nameof(VisibleSentencesStayMutable));
}

static void ChangesBeyondSafetyWindowAreReported()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("One sentence. Two sentence. Three sentence. Four sentence.");
    assembler.Apply("Two sentence. Three sentence. Four sentence.");
    var update = assembler.Apply(
        "One changed. Two sentence. Three sentence. Four sentence.");

    AssertTrue(update.SafetyViolation, nameof(ChangesBeyondSafetyWindowAreReported));
}

static void RestartKeepsPreviousSegment()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("Before restart. Still pending.");
    string flushed = assembler.StartNewSegment();
    var update = assembler.Apply("After restart. New window.");

    AssertEqual(
        "Before restart. Still pending.",
        flushed,
        nameof(RestartKeepsPreviousSegment) + " flushed text");
    AssertEqual(
        "Before restart. Still pending. After restart. New window.",
        update.FullText,
        nameof(RestartKeepsPreviousSegment));
}

static void PunctuationRevisionsDoNotShiftWordStarts()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply(
        "Evil was about to walk in that door. Four teenage girls, their frozen yogurt shop. " +
        "Just a tragedy. They were each shot, execution style, cold blooded. Who killed these girls");
    assembler.Apply(
        "Evil was about to walk in that door. Four teenage girls, their frozen yogurt shop. " +
        "Just a tragedy. They were each shot, execution style, cold blooded. Who killed these girls? " +
        "Wherever you listen to podcasts or listen ad free with twenty twenty true crime.");
    var update = assembler.Apply(
        "Evil was about to walk in that door. Four teenage girls, their frozen yogurt shop. " +
        "Just a tragedy. They were each shot execution style, cold blooded. Who killed these girls? " +
        "Wherever you listen to podcasts or listen ad free with twenty twenty true crime. " +
        "Plus you're watching America's number one streaming News Live.");

    AssertTrue(
        update.FullText.Contains("Who killed these girls", StringComparison.Ordinal),
        nameof(PunctuationRevisionsDoNotShiftWordStarts) + " who");
    AssertTrue(
        update.FullText.Contains("Plus you're watching", StringComparison.Ordinal),
        nameof(PunctuationRevisionsDoNotShiftWordStarts) + " plus");
}

static void LeadingPunctuationDoesNotMoveWindowStart()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("Either you know in meetings or email.");
    var update = assembler.Apply("Either, you know, in meetings or email.");

    AssertEqual(
        "Either, you know, in meetings or email.",
        update.FullText,
        nameof(LeadingPunctuationDoesNotMoveWindowStart));
    AssertTrue(!update.SafetyViolation,
        nameof(LeadingPunctuationDoesNotMoveWindowStart) + " safety");
}

static void WeakAnchorStartsAndThenUpdatesNewSegment()
{
    var assembler = new TranscriptAssembler();
    string firstSegment = string.Join(" ", Enumerable.Repeat("Earlier stable material.", 8));
    assembler.Apply(firstSegment);
    assembler.Apply("Has.");
    var update = assembler.Apply("Has been updated into a complete new segment.");

    AssertEqual(
        firstSegment + " Has been updated into a complete new segment.",
        update.FullText,
        nameof(WeakAnchorStartsAndThenUpdatesNewSegment));
}

static void FormatsReadableParagraphsWithoutChangingText()
{
    const string source =
        "One sentence. Two sentence. Three sentence. Four sentence. " +
        "Five sentence. Six sentence. Seven unfinished";
    string formatted = TranscriptParagraphFormatter.Format(source);
    string[] paragraphs = formatted.Split(
        Environment.NewLine + Environment.NewLine,
        StringSplitOptions.None);

    AssertEqual("3", paragraphs.Length.ToString(),
        nameof(FormatsReadableParagraphsWithoutChangingText) + " paragraph count");
    AssertEqual(source, formatted.Replace(Environment.NewLine + Environment.NewLine, " "),
        nameof(FormatsReadableParagraphsWithoutChangingText) + " text preservation");
}

static void DoesNotSplitCommonAbbreviations()
{
    const string source =
        "Dr. Smith works in the U.S. today. Second sentence. Third sentence.";
    string formatted = TranscriptParagraphFormatter.Format(source, 1, 500);
    string separator = Environment.NewLine + Environment.NewLine;

    AssertTrue(!formatted.Contains("Dr." + separator, StringComparison.Ordinal),
        nameof(DoesNotSplitCommonAbbreviations) + " title");
    AssertTrue(!formatted.Contains("U.S." + separator, StringComparison.Ordinal),
        nameof(DoesNotSplitCommonAbbreviations) + " initials");
    AssertEqual("3", formatted.Split(separator, StringSplitOptions.None).Length.ToString(),
        nameof(DoesNotSplitCommonAbbreviations) + " paragraph count");
}

static void ResumeMarkerIsAnIndependentFormattingBoundary()
{
    const string source =
        "Before pause first sentence. Before pause second sentence. " +
        "After resume first sentence. After resume second sentence.";
    int boundaryPosition = source.IndexOf("After resume", StringComparison.Ordinal);
    const string marker = "========== CONTINUE 2026-11-19 14:32:08 ==========";

    string formatted = TranscriptDocumentFormatter.Format(
        source,
        new[] { new TranscriptBoundary(boundaryPosition, marker) });
    string separator = Environment.NewLine + Environment.NewLine;

    AssertTrue(
        formatted.Contains("second sentence." + separator + marker + separator + "After resume"),
        nameof(ResumeMarkerIsAnIndependentFormattingBoundary));
    AssertEqual(
        source,
        formatted.Replace(separator + marker + separator, " "),
        nameof(ResumeMarkerIsAnIndependentFormattingBoundary) + " text preservation");
}

static void ResumeDiscardsExcludedIntervalAndCapturesOnlyNewText()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("Recorded before pause.");
    assembler.StartNewSegment();
    assembler.PrimeIgnoredWindow("Intentionally excluded first part. Excluded second part.");

    assembler.Apply(
        "Intentionally excluded first part. Excluded second part. New content begins.");
    var update = assembler.Apply(
        "Excluded second part. New content begins. More useful content.");

    AssertEqual(
        "Recorded before pause. New content begins. More useful content.",
        update.FullText,
        nameof(ResumeDiscardsExcludedIntervalAndCapturesOnlyNewText));
    AssertTrue(
        !update.FullText.Contains("excluded", StringComparison.OrdinalIgnoreCase),
        nameof(ResumeDiscardsExcludedIntervalAndCapturesOnlyNewText) + " excluded text");
}

static void StartBoundaryDiscardsEarlierCaptionsAndCapturesOnlyNewText()
{
    var document = new TranscriptSessionDocument();
    const string marker = "========== STARTED 2026-12-10 10:30:00 ==========";
    const string ignored =
        "Thirty minutes of intentionally ignored noise. Existing unfinished phrase.";

    document.StartWithBoundary(marker, ignored);
    document.ApplySnapshot(
        ignored + " First fully captured wanted phrase. More wanted content.");

    AssertTrue(
        document.FullDocument.StartsWith(marker, StringComparison.Ordinal),
        nameof(StartBoundaryDiscardsEarlierCaptionsAndCapturesOnlyNewText) + " marker");
    AssertTrue(
        document.FullDocument.Contains(
            "First fully captured wanted phrase. More wanted content.",
            StringComparison.Ordinal),
        nameof(StartBoundaryDiscardsEarlierCaptionsAndCapturesOnlyNewText) + " wanted text");
    AssertTrue(
        !document.FullDocument.Contains("ignored noise", StringComparison.OrdinalIgnoreCase) &&
        !document.FullDocument.Contains("unfinished phrase", StringComparison.OrdinalIgnoreCase),
        nameof(StartBoundaryDiscardsEarlierCaptionsAndCapturesOnlyNewText) + " excluded text");
}

static void FinishedBoundaryRemainsAfterPostStopEditing()
{
    var document = new TranscriptSessionDocument();
    const string started = "========== STARTED 2026-12-10 10:30:00 ==========";
    const string finished =
        "========== RECORDING FINISHED 2026-12-10 11:15:42 — FILE SAVED ==========";

    document.StartWithBoundary(started, string.Empty);
    document.ApplySnapshot("Captured text before stopping.");
    document.FreezeActiveSegment();
    document.FinishWithBoundary(finished);

    AssertTrue(
        document.FullDocument.EndsWith(finished, StringComparison.Ordinal),
        nameof(FinishedBoundaryRemainsAfterPostStopEditing) + " marker");

    document.ReplaceFrozenDocument(
        document.FullDocument.Replace(
            "Captured text",
            "Corrected text",
            StringComparison.Ordinal));

    AssertTrue(
        document.FullDocument.Contains("Corrected text before stopping.", StringComparison.Ordinal),
        nameof(FinishedBoundaryRemainsAfterPostStopEditing) + " correction");
    AssertTrue(
        document.FullDocument.EndsWith(finished, StringComparison.Ordinal),
        nameof(FinishedBoundaryRemainsAfterPostStopEditing) + " marker preserved");
}

static void ResumeWorksWithShortExcludedBaseline()
{
    var assembler = new TranscriptAssembler();
    assembler.Apply("Before pause.");
    assembler.StartNewSegment();
    assembler.PrimeIgnoredWindow("OK.");

    var update = assembler.Apply("OK. New content after resume.");

    AssertEqual(
        "Before pause. New content after resume.",
        update.FullText,
        nameof(ResumeWorksWithShortExcludedBaseline));
}

static void ResumePreservesVeryShortWantedPhrases()
{
    var firstAssembler = new TranscriptAssembler();
    firstAssembler.Apply("Before first pause.");
    firstAssembler.StartNewSegment();
    firstAssembler.PrimeIgnoredWindow("Excluded interval.");
    var firstUpdate = firstAssembler.Apply("Excluded interval. I see.");

    AssertEqual(
        "Before first pause. I see.",
        firstUpdate.FullText,
        nameof(ResumePreservesVeryShortWantedPhrases) + " I see");

    var secondAssembler = new TranscriptAssembler();
    secondAssembler.Apply("Before second pause.");
    secondAssembler.StartNewSegment();
    secondAssembler.PrimeIgnoredWindow("Another excluded interval.");
    var secondUpdate = secondAssembler.Apply("Another excluded interval. OK.");

    AssertEqual(
        "Before second pause. OK.",
        secondUpdate.FullText,
        nameof(ResumePreservesVeryShortWantedPhrases) + " OK");
}

static void HeldTranscriptViewDefersUpdatesUntilRelease()
{
    var view = new TranscriptViewBuffer();
    AssertTrue(view.Receive("First visible text."),
        nameof(HeldTranscriptViewDefersUpdatesUntilRelease) + " initial update");

    view.Hold();
    AssertTrue(!view.Receive("First visible text. New background text."),
        nameof(HeldTranscriptViewDefersUpdatesUntilRelease) + " held update");
    AssertEqual(
        "First visible text. New background text.",
        view.LatestText,
        nameof(HeldTranscriptViewDefersUpdatesUntilRelease) + " latest text retained");

    AssertEqual(
        "First visible text. New background text.",
        view.Release(),
        nameof(HeldTranscriptViewDefersUpdatesUntilRelease) + " released text");
    AssertTrue(!view.IsHeld,
        nameof(HeldTranscriptViewDefersUpdatesUntilRelease) + " released state");
}

static void CorrectionRulesHandlePhrasesAcronymsAndPossessives()
{
    var corrections = new TranscriptCorrectionService();
    corrections.AddRule("Jensen Wong", "Jensen Huang", remember: false);
    corrections.AddRule("Ceos", "CEOs", remember: false);

    AssertEqual(
        "Jensen Huang met other CEOs. Jensen Huang's answer followed.",
        corrections.Apply(
            "Jensen Wong met other Ceos. Jensen Wong's answer followed."),
        nameof(CorrectionRulesHandlePhrasesAcronymsAndPossessives));
}

static void TargetedCorrectionChangesOnlySelectedOccurrence()
{
    const string original = "abcd first. Keep this abcd. Final abcd.";
    int selected = original.IndexOf("abcd", original.IndexOf("abcd") + 1);
    var corrections = new TargetedTranscriptCorrectionService();
    Guid correctionId = corrections.AddCorrection(
        original,
        selected,
        "abcd".Length,
        "acd");

    AssertTrue(
        corrections.CanApply(correctionId, original),
        nameof(TargetedCorrectionChangesOnlySelectedOccurrence) + " can apply");
    AssertEqual(
        "abcd first. Keep this acd. Final abcd.",
        corrections.Apply(original),
        nameof(TargetedCorrectionChangesOnlySelectedOccurrence));
}

static void TargetedCorrectionSurvivesAppendedLiveText()
{
    const string anchor = "Question. Jensen Wong answered.";
    int selected = anchor.IndexOf("Jensen Wong", StringComparison.Ordinal);
    var corrections = new TargetedTranscriptCorrectionService();
    corrections.AddCorrection(
        anchor,
        selected,
        "Jensen Wong".Length,
        "Jensen Huang");

    AssertEqual(
        "Question. Jensen Huang answered. More live text arrived.",
        corrections.Apply(anchor + " More live text arrived."),
        nameof(TargetedCorrectionSurvivesAppendedLiveText));
}

static void VocabularyRuleCanStartAfterExistingText()
{
    var corrections = new TranscriptCorrectionService();
    const string existing = "abcd already captured. ";
    corrections.AddVocabularyRule("abcd", "acd", existing.Length);

    AssertEqual(
        "abcd already captured. acd arrived later.",
        corrections.Apply(existing + "abcd arrived later."),
        nameof(VocabularyRuleCanStartAfterExistingText));
}

AudioMixerKeepsOnlyRecordedFrames();
WheelScrollsOneLinePerDetentInEitherDirection();
TranscriptPositionsStayAtTheEditedFragment();
TemporaryPeriodsAreReplaced();
RollingWindowKeepsDroppedHistory();
RepeatedLeadingWordDoesNotDropRolledSentence();
PreviousSentenceCanStillChange();
VisibleSentencesStayMutable();
ChangesBeyondSafetyWindowAreReported();
RestartKeepsPreviousSegment();
PunctuationRevisionsDoNotShiftWordStarts();
LeadingPunctuationDoesNotMoveWindowStart();
WeakAnchorStartsAndThenUpdatesNewSegment();
FormatsReadableParagraphsWithoutChangingText();
DoesNotSplitCommonAbbreviations();
ResumeMarkerIsAnIndependentFormattingBoundary();
ResumeDiscardsExcludedIntervalAndCapturesOnlyNewText();
StartBoundaryDiscardsEarlierCaptionsAndCapturesOnlyNewText();
FinishedBoundaryRemainsAfterPostStopEditing();
ResumeWorksWithShortExcludedBaseline();
ResumePreservesVeryShortWantedPhrases();
EditedFrozenTextSurvivesResume();
EarlierBlocksRemainEditableAfterSeveralResumes();
HeldTranscriptViewDefersUpdatesUntilRelease();
CorrectionRulesHandlePhrasesAcronymsAndPossessives();
TargetedCorrectionChangesOnlySelectedOccurrence();
TargetedCorrectionSurvivesAppendedLiveText();
VocabularyRuleCanStartAfterExistingText();

Console.WriteLine("All TranscriptAssembler tests passed.");
