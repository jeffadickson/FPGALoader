using System.Text.Json;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Catalog;
using RailwayForge;

namespace FpgaLoader.Core.Tests;

public sealed class RailwayForgeIntegrationTests
{
    [Fact]
    public async Task CommandResult_SyncAndAsyncCombinators_ShortCircuitAndPreserveOutcomeUnknown()
    {
        bool sideEffectOnOkRan = false;
        CommandError? tappedError = null;
        bool downstreamExecuted = false;

        // Happy path sync chain
        int okOut = CommandResult<int>.Ok(10)
            .Ensure(v => v > 0, CommandError.Validation("non_positive", "Must be positive."))
            .Map(v => v * 2)
            .Bind(v => CommandResult<int>.Ok(v + 5))
            .Tap(v => sideEffectOnOkRan = v == 25)
            .Match(v => v, _ => -1);

        Assert.Equal(25, okOut);
        Assert.True(sideEffectOnOkRan);

        // Failure short-circuits and preserves OutcomeUnknown + RecoveryReport
        var recovery = new RecoveryReport("flash.write", 0x1000, 256, 0x1000, "Inspect sector before retry.");
        var ambiguous = CommandResult<int>.Fail(CommandError.UnknownOutcome("flash_program_ambiguous", "Write timed out.", recovery));

        var shortCircuited = ambiguous
            .Ensure(_ =>
            {
                downstreamExecuted = true;
                return false;
            }, CommandError.Validation("should_not_run", "Should not run."))
            .Map(v =>
            {
                downstreamExecuted = true;
                return v + 1;
            })
            .Bind(v =>
            {
                downstreamExecuted = true;
                return CommandResult<string>.Ok(v.ToString());
            })
            .TapError(err => tappedError = err)
            .MapError(err => err with { Phase = "reconcile" });

        Assert.False(downstreamExecuted);
        Assert.NotNull(tappedError);
        Assert.True(shortCircuited.IsFailure);
        Assert.True(shortCircuited.Error!.OutcomeUnknown);
        Assert.Equal("flash_program_ambiguous", shortCircuited.Error.Code);
        Assert.Equal("reconcile", shortCircuited.Error.Phase);
        Assert.Equal(recovery, shortCircuited.Error.Recovery);

        // Recover & OrElse
        Assert.Equal("fallback", shortCircuited.Recover(_ => "fallback"));
        var recovered = ambiguous.OrElse(err => CommandResult<int>.Ok(err.OutcomeUnknown ? 777 : 0));
        Assert.True(recovered.IsSuccess);
        Assert.Equal(777, recovered.Value);

        // Task<CommandResult<T>> combinators
        bool taskDownstream = false;
        var taskOk = await Task.FromResult(CommandResult<int>.Ok(4))
            .EnsureAsync(v => v % 2 == 0, CommandError.Validation("odd", "Odd."))
            .MapAsync(v => v * 3)
            .BindAsync(v => Task.FromResult(CommandResult<int>.Ok(v + 1)))
            .TapAsync(_ => Task.CompletedTask);
        Assert.True(taskOk.IsSuccess);
        Assert.Equal(13, taskOk.Value);

        var taskFail = await Task.FromResult(CommandResult<int>.Ok(3))
            .EnsureAsync(v => v % 2 == 0, v => CommandError.Validation("odd", $"Expected even, got {v}."))
            .MapAsync(v =>
            {
                taskDownstream = true;
                return v * 10;
            });
        Assert.False(taskDownstream);
        Assert.True(taskFail.IsFailure);
        Assert.Equal("odd", taskFail.Error!.Code);

        // ValueTask<CommandResult<T>> combinators
        bool vtDownstream = false;
        var vtOk = await ValueTask.FromResult(CommandResult<int>.Ok(6))
            .EnsureAsync(v => v > 0, CommandError.Validation("neg", "Neg."))
            .BindAsync(v => ValueTask.FromResult(CommandResult<string>.Ok($"v={v}")))
            .MapAsync(s => s.ToUpperInvariant());
        Assert.True(vtOk.IsSuccess);
        Assert.Equal("V=6", vtOk.Value);

        var vtFail = await ValueTask.FromResult(CommandResult<int>.Fail("boom", "Boom"))
            .BindAsync(v =>
            {
                vtDownstream = true;
                return ValueTask.FromResult(CommandResult<int>.Ok(v));
            });
        Assert.False(vtDownstream);
        Assert.True(vtFail.IsFailure);
        Assert.Equal("boom", vtFail.Error!.Code);
    }

    [Fact]
    public void HardwareCatalog_ValidateAllIntegrity_AccumulatesAllBrokenReferences()
    {
        var cables = new[]
        {
            new CableDescriptor("bad_clk_cable", "Bad Clock Cable", "ftdi-mpsse", 0x0403, 0x6010, "A", 50_000_000, 1_000_000, true, false, false, null, QualificationLevel.Experimental),
        };
        var parts = new[]
        {
            new PartDescriptor("bad_ir_part", "Bad", "bad", 0x12345678, 0x0FFFFFFF, 1, DeviceCapabilities.None, null, QualificationLevel.Experimental),
        };
        var boards = new[]
        {
            new BoardDescriptor("broken_board", "Broken Board", "missing_part", "missing_cable", null, null, null, false, QualificationLevel.Experimental),
        };

        var brokenCatalog = new HardwareCatalog(cables, parts, boards, []);
        Result<IReadOnlyList<CommandError>> validation = brokenCatalog.ValidateAllIntegrity();

        Assert.True(validation.TryGetError(out var errors));
        Assert.Equal(4, errors!.Count);
        Assert.Contains(errors, e => e.Code == "invalid_cable_clock");
        Assert.Contains(errors, e => e.Code == "invalid_part");
        Assert.Contains(errors, e => e.Code == "missing_board_part");
        Assert.Contains(errors, e => e.Code == "missing_board_cable");

        Assert.True(HardwareCatalog.Default.ValidateAllIntegrity().IsOk);
    }

    [Fact]
    public void CommandResult_InteroperatesWithRailwayForgeContextualError_WrapCause_AndStatePassingValidationBag()
    {
        var recovery = new RecoveryReport("flash.write", 0x2000, 4096, 0x2000, "Inspect flash status register before retry.");
        CommandError rootCause = CommandError.UnknownOutcome("spi_wip_timeout", "WIP poll timed out.", recovery);

        Result<int, ContextualError<CommandError>> withTrail = CommandResult<int>.Fail(rootCause)
            .ToRailwayResult()
            .WithContext("program page", ErrorMetadata.Of("offset", "0x2000"), ErrorMetadata.Of("pageSize", 256))
            .WithContext("write flash image");

        Assert.True(withTrail.TryGetError(out ContextualError<CommandError> ctxErr));
        Assert.Equal(2, ctxErr.ContextDepth);
        Assert.Equal("write flash image", ctxErr.ContextFrames[0].Context);
        Assert.Equal("program page", ctxErr.ContextFrames[1].Context);
        Assert.True(ctxErr.Cause.OutcomeUnknown);
        Assert.Equal(recovery, ctxErr.Cause.Recovery);

        // WrapCause across error domains preserves the original CommandError as RootCauseObject
        CommandError outer = CommandError.Execution("command_failed", "Flash programming aborted.");
        Result<int, ContextualError<CommandError>> wrapped = CommandResult<int>.Fail(rootCause)
            .ToRailwayResult()
            .WrapCause(outer, "execute flash.write");

        Assert.True(wrapped.TryGetError(out ContextualError<CommandError> wrappedErr));
        Assert.Equal("command_failed", wrappedErr.Cause.Code);
        Assert.Same(rootCause, ((IContextualError)wrappedErr).RootCauseObject);

        // Closure-free ValidationBag.Check<TState>
        var bag = new ValidationBag<CommandError>();
        bag.Check(false, "tangprimer20k", static board => CommandError.Validation("bad_board", $"Invalid board '{board}'."));
        Result<IReadOnlyList<CommandError>> bagRes = bag.Build();
        Assert.True(bagRes.TryGetError(out var bagErrors));
        Assert.Single(bagErrors!);
        Assert.Equal("bad_board", bagErrors![0].Code);
    }

    [Fact]
    public async Task CommandResult_WithContext_PreservesOrderingJsonOmissionAndOutcomeUnknown()
    {
        bool factoryCalledOnOk = false;
        var ok = CommandResult<int>.Ok(42)
            .WithContext("outer stage")
            .WithContext(() =>
            {
                factoryCalledOnOk = true;
                return "should not run";
            });
        Assert.True(ok.IsSuccess);
        Assert.Equal(42, ok.Value);
        Assert.False(factoryCalledOnOk);

        // Without context, JSON omits "Context" for backwards compatibility
        CommandError plainErr = CommandError.Validation("bad_input", "Bad input.");
        string plainJson = JsonSerializer.Serialize(CommandResult<int>.Fail(plainErr));
        Assert.DoesNotContain("\"Context\"", plainJson);

        // Multi-layer WithContext across sync, Task, and ValueTask preserves outermost-first order and RecoveryReport
        var recovery = new RecoveryReport("flash.write", 0x4000, 512, 0x4000, "Verify flash sector before retry.");
        CommandError root = CommandError.UnknownOutcome("spi_timeout", "WIP poll timed out.", recovery);

        CommandResult<int> syncRes = CommandResult<int>.Fail(root)
            .WithContext("program page", ErrorMetadata.Of("offset", "0x4000"), ErrorMetadata.Of("bytes", 256));

        CommandResult<int> vtRes = await ValueTask.FromResult(syncRes)
            .WithContextAsync("write flash segment", ErrorMetadata.Of("segment", 1));

        CommandResult<int> taskRes = await Task.FromResult(vtRes)
            .WithContextAsync(() => "execute flash.write");

        Assert.True(taskRes.IsFailure);
        CommandError err = taskRes.Error!;
        Assert.Equal("spi_timeout", err.Code);
        Assert.True(err.OutcomeUnknown);
        Assert.Equal(recovery, err.Recovery);
        Assert.NotNull(err.Context);
        Assert.Equal(3, err.Context!.Count);
        Assert.Equal("execute flash.write", err.Context[0]);
        Assert.Contains("write flash segment", err.Context[1]);
        Assert.Contains("segment=1", err.Context[1]);
        Assert.Contains("program page", err.Context[2]);
        Assert.Contains("offset=0x4000", err.Context[2]);

        string ctxJson = JsonSerializer.Serialize(taskRes);
        Assert.Contains("\"Context\"", ctxJson);
        var roundTrip = JsonSerializer.Deserialize<CommandResult<int>>(ctxJson);
        Assert.NotNull(roundTrip);
        Assert.True(roundTrip!.IsFailure);
        Assert.Equal(err.Context, roundTrip.Error!.Context);

        // FromContextualResult materializes RailwayForge ContextualError<CommandError>
        Result<int, ContextualError<CommandError>> railwayCtx = CommandResult<int>.Fail(root)
            .ToRailwayResult()
            .WithContext("inner op", ErrorMetadata.Of("k", "v"))
            .WithContext("outer op");
        CommandResult<int> materialized = CommandResult<int>.FromContextualResult(railwayCtx);
        Assert.True(materialized.IsFailure);
        Assert.Equal(2, materialized.Error!.Context!.Count);
        Assert.Equal("outer op", materialized.Error.Context[0]);
        Assert.Contains("inner op", materialized.Error.Context[1]);
        Assert.True(materialized.Error.OutcomeUnknown);
        Assert.Equal(recovery, materialized.Error.Recovery);
    }
}
