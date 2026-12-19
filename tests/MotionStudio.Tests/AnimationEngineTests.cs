using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using Xunit;

namespace MotionStudio.Tests;

public sealed class AnimationEngineTests
{
    private static ProjectSessionService CreateSession(out UndoRedoService undoRedo, out PlaybackService playback)
    {
        undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        playback = new PlaybackService();
        return new ProjectSessionService(undoRedo, serializer);
    }

    [Fact]
    public void KeyframeCreationSortingMovementAndDeletion_WorkDeterministically()
    {
        var prop = new AnimatedProperty(AnimatedPropertyType.PositionX);

        // Insert out of order
        var k30 = prop.AddOrUpdateKeyframe(30, 300);
        var k0 = prop.AddOrUpdateKeyframe(0, 100);
        var k15 = prop.AddOrUpdateKeyframe(15, 200);

        Assert.Equal([0L, 15L, 30L], prop.Keyframes.Select(k => k.Frame).ToArray());

        // Duplicate frame updates existing rather than adding duplicate
        var updated = prop.AddOrUpdateKeyframe(15, 250);
        Assert.Same(k15, updated);
        Assert.Equal(250, prop.FindKeyframeAtFrame(15)!.Value);
        Assert.Equal(3, prop.Keyframes.Count);

        // Move keyframe and verify re-sorting
        Assert.True(prop.MoveKeyframe(k30.KeyframeId, 5));
        Assert.Equal([0L, 5L, 15L], prop.Keyframes.Select(k => k.Frame).ToArray());

        // Collision on move is rejected
        Assert.False(prop.MoveKeyframe(k0.KeyframeId, 5));

        // Deletion
        Assert.True(prop.RemoveKeyframe(k15.KeyframeId));
        Assert.Equal(2, prop.Keyframes.Count);
    }

    [Fact]
    public void AnimationEvaluator_HandlesEmptySingleBeforeAndAfterKeyframes()
    {
        var prop = new AnimatedProperty(AnimatedPropertyType.Opacity);
        Assert.Equal(88.0, AnimationEvaluator.Evaluate(prop, 10, 88.0));

        prop.AddOrUpdateKeyframe(20, 50.0);
        Assert.Equal(50.0, AnimationEvaluator.Evaluate(prop, 0, 100.0));
        Assert.Equal(50.0, AnimationEvaluator.Evaluate(prop, 20, 100.0));
        Assert.Equal(50.0, AnimationEvaluator.Evaluate(prop, 100, 100.0));

        prop.AddOrUpdateKeyframe(40, 90.0);
        Assert.Equal(50.0, AnimationEvaluator.Evaluate(prop, 5, 100.0));
        Assert.Equal(90.0, AnimationEvaluator.Evaluate(prop, 60, 100.0));
    }

    [Fact]
    public void AnimationEvaluator_SupportsLinearEaseInEaseOutEaseInOutAndBezier()
    {
        var linear = new AnimatedProperty(AnimatedPropertyType.PositionX);
        linear.AddOrUpdateKeyframe(0, 0, KeyframeInterpolation.Linear);
        linear.AddOrUpdateKeyframe(10, 100);
        Assert.Equal(50.0, AnimationEvaluator.Evaluate(linear, 5, 0), 3);

        var easeIn = new AnimatedProperty(AnimatedPropertyType.PositionX);
        easeIn.AddOrUpdateKeyframe(0, 0, KeyframeInterpolation.EaseIn);
        easeIn.AddOrUpdateKeyframe(10, 100);
        var easeInMid = AnimationEvaluator.Evaluate(easeIn, 5, 0);
        Assert.True(easeInMid < 50.0);

        var easeOut = new AnimatedProperty(AnimatedPropertyType.PositionX);
        easeOut.AddOrUpdateKeyframe(0, 0, KeyframeInterpolation.EaseOut);
        easeOut.AddOrUpdateKeyframe(10, 100);
        var easeOutMid = AnimationEvaluator.Evaluate(easeOut, 5, 0);
        Assert.True(easeOutMid > 50.0);

        var easeInOut = new AnimatedProperty(AnimatedPropertyType.PositionX);
        easeInOut.AddOrUpdateKeyframe(0, 0, KeyframeInterpolation.EaseInOut);
        easeInOut.AddOrUpdateKeyframe(10, 100);
        Assert.Equal(50.0, AnimationEvaluator.Evaluate(easeInOut, 5, 0), 3);

        var bezier = new AnimatedProperty(AnimatedPropertyType.PositionX);
        bezier.AddOrUpdateKeyframe(0, 0, KeyframeInterpolation.Bezier, outHandle: new BezierHandle(0.25, 0.8));
        bezier.AddOrUpdateKeyframe(10, 100, inHandle: new BezierHandle(0.75, 0.2));
        var bezierMid = AnimationEvaluator.Evaluate(bezier, 5, 0);
        Assert.InRange(bezierMid, 0.1, 99.9);
    }

    [Fact]
    public void UndoRedo_SupportsAllAnimationOperations()
    {
        var session = CreateSession(out var undoRedo, out _);
        var layer = session.AddLayer(LayerType.Shape, "Animated Shape");
        undoRedo.Clear();

        var kf = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.Rotation, 0, 0);
        Assert.Single(layer.GetAnimatedProperty(AnimatedPropertyType.Rotation)!.Keyframes);

        undoRedo.Undo();
        Assert.Empty(layer.GetAnimatedProperty(AnimatedPropertyType.Rotation)!.Keyframes);

        undoRedo.Redo();
        Assert.Single(layer.GetAnimatedProperty(AnimatedPropertyType.Rotation)!.Keyframes);

        session.MoveKeyframe(layer.LayerId, AnimatedPropertyType.Rotation, kf.KeyframeId, 24);
        Assert.Equal(24, kf.Frame);
        undoRedo.Undo();
        Assert.Equal(0, kf.Frame);

        session.UpdateKeyframeValue(layer.LayerId, AnimatedPropertyType.Rotation, kf.KeyframeId, 180);
        Assert.Equal(180, kf.Value);
        undoRedo.Undo();
        Assert.Equal(0, kf.Value);

        session.UpdateKeyframeInterpolation(
            layer.LayerId,
            AnimatedPropertyType.Rotation,
            kf.KeyframeId,
            KeyframeInterpolation.Bezier,
            new BezierHandle(0.2, 0.9),
            new BezierHandle(0.8, 0.1));
        Assert.Equal(KeyframeInterpolation.Bezier, kf.Interpolation);
        undoRedo.Undo();
        Assert.Equal(KeyframeInterpolation.Linear, kf.Interpolation);

        session.RemoveKeyframe(layer.LayerId, AnimatedPropertyType.Rotation, kf.KeyframeId);
        Assert.Empty(layer.GetAnimatedProperty(AnimatedPropertyType.Rotation)!.Keyframes);
        undoRedo.Undo();
        Assert.Single(layer.GetAnimatedProperty(AnimatedPropertyType.Rotation)!.Keyframes);
    }

    [Fact]
    public async Task Serialization_PreservesKeyframesInterpolationAndBezierHandles()
    {
        var session = CreateSession(out _, out _);
        var layer = session.AddLayer(LayerType.Shape, "Animated Shape");

        var k1 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.ScaleX, 0, 100, KeyframeInterpolation.Bezier);
        session.UpdateKeyframeInterpolation(
            layer.LayerId,
            AnimatedPropertyType.ScaleX,
            k1.KeyframeId,
            KeyframeInterpolation.Bezier,
            new BezierHandle(0.4, 0.1),
            new BezierHandle(0.6, 0.9));
        var k2 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.ScaleX, 30, 200, KeyframeInterpolation.EaseOut);

        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_anim_{Guid.NewGuid():N}.motionstudio");
        try
        {
            await session.SaveProjectAsAsync(tempFile);

            var reopened = CreateSession(out _, out _);
            var openResult = await reopened.OpenProjectAsync(tempFile);
            Assert.True(openResult.IsSuccess);

            var restoredLayer = reopened.ActiveComposition!.FindLayer(layer.LayerId)!;
            var restoredProp = restoredLayer.GetAnimatedProperty(AnimatedPropertyType.ScaleX)!;
            Assert.Equal(2, restoredProp.Keyframes.Count);

            var r1 = restoredProp.FindKeyframe(k1.KeyframeId)!;
            Assert.Equal(0, r1.Frame);
            Assert.Equal(100, r1.Value);
            Assert.Equal(KeyframeInterpolation.Bezier, r1.Interpolation);
            Assert.Equal(0.4, r1.InHandle!.X, 3);
            Assert.Equal(0.9, r1.OutHandle!.Y, 3);

            var r2 = restoredProp.FindKeyframe(k2.KeyframeId)!;
            Assert.Equal(30, r2.Frame);
            Assert.Equal(200, r2.Value);
            Assert.Equal(KeyframeInterpolation.EaseOut, r2.Interpolation);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void PlaybackService_RespectsFrameRateDurationAndStop()
    {
        using var playback = new PlaybackService();
        playback.Configure(30.0, TimeSpan.FromSeconds(5));

        Assert.Equal(150, playback.TotalFrames);
        playback.SeekToFrame(45);
        Assert.Equal(45, playback.CurrentFrame);
        Assert.Equal("00:00:01:15", playback.Timecode);

        playback.StepForward();
        Assert.Equal(46, playback.CurrentFrame);

        playback.Stop();
        Assert.False(playback.IsPlaying);
        Assert.Equal(0, playback.CurrentFrame);
    }

    [Fact]
    public void Phase10_CubicBezierSolver_AccuracyDegenerateSlopesOvershootAndHoldInterpolation()
    {
        // 1. Exact identity diagonal & endpoints
        Assert.Equal(0.0, AnimationEvaluator.SolveCubicBezier(0.0, BezierHandle.EasyEaseOut, BezierHandle.EasyEaseIn), 6);
        Assert.Equal(1.0, AnimationEvaluator.SolveCubicBezier(1.0, BezierHandle.EasyEaseOut, BezierHandle.EasyEaseIn), 6);
        Assert.Equal(0.0, AnimationEvaluator.SolveCubicBezier(-0.5, BezierHandle.EasyEaseOut, BezierHandle.EasyEaseIn), 6);
        Assert.Equal(1.0, AnimationEvaluator.SolveCubicBezier(1.5, BezierHandle.EasyEaseOut, BezierHandle.EasyEaseIn), 6);
        Assert.Equal(0.37, AnimationEvaluator.SolveCubicBezier(0.37, BezierHandle.LinearOut, BezierHandle.LinearIn), 5);

        // 2. Symmetric Easy Ease S-curve accuracy & symmetry
        var mid = AnimationEvaluator.SolveCubicBezier(0.5, BezierHandle.EasyEaseOut, BezierHandle.EasyEaseIn);
        var q1 = AnimationEvaluator.SolveCubicBezier(0.25, BezierHandle.EasyEaseOut, BezierHandle.EasyEaseIn);
        var q3 = AnimationEvaluator.SolveCubicBezier(0.75, BezierHandle.EasyEaseOut, BezierHandle.EasyEaseIn);
        Assert.Equal(0.5, mid, 5);
        Assert.True(q1 < 0.25);
        Assert.True(q3 > 0.75);
        Assert.Equal(1.0, q1 + q3, 5);

        // 3. Degenerate / zero-slope / vertical-slope handles (must never divide by zero or return NaN)
        var degeneratePairs = new[]
        {
            (new BezierHandle(0.0, 0.0), new BezierHandle(1.0, 1.0)),
            (new BezierHandle(0.0, 1.0), new BezierHandle(0.0, 1.0)),
            (new BezierHandle(1.0, 0.0), new BezierHandle(1.0, 0.0)),
            (new BezierHandle(0.5, 0.0), new BezierHandle(0.5, 1.0))
        };
        foreach (var (p1, p2) in degeneratePairs)
        {
            for (var step = 1; step < 10; step++)
            {
                var x = step / 10.0;
                var y = AnimationEvaluator.SolveCubicBezier(x, p1, p2);
                Assert.True(double.IsFinite(y), $"Expected finite Bezier output for p1={p1}, p2={p2}, x={x}");
            }
        }

        // 4. Anticipation/overshoot Bezier handles work smoothly and Opacity evaluation clamps safely to [0..100]
        var overshoot = new AnimatedProperty(AnimatedPropertyType.PositionX);
        overshoot.AddOrUpdateKeyframe(0, 100.0, KeyframeInterpolation.Bezier, outHandle: new BezierHandle(0.3, -0.6));
        overshoot.AddOrUpdateKeyframe(20, 200.0, KeyframeInterpolation.Bezier, inHandle: new BezierHandle(0.7, 1.6));
        Assert.True(AnimationEvaluator.Evaluate(overshoot, 3.0, 100.0) < 100.0);
        Assert.True(AnimationEvaluator.Evaluate(overshoot, 17.0, 100.0) > 200.0);

        var layer = new Layer(Guid.NewGuid(), "Opacity Overshoot Test", LayerType.Solid);
        var opProp = layer.GetOrCreateAnimatedProperty(AnimatedPropertyType.Opacity);
        opProp.AddOrUpdateKeyframe(0, 0.0, KeyframeInterpolation.Bezier, outHandle: new BezierHandle(0.3, -0.8));
        opProp.AddOrUpdateKeyframe(20, 100.0, KeyframeInterpolation.Bezier, inHandle: new BezierHandle(0.7, 1.8));
        var (_, evalOpacityLow) = AnimationEvaluator.EvaluateLayerState(layer, 3);
        var (_, evalOpacityHigh) = AnimationEvaluator.EvaluateLayerState(layer, 17);
        Assert.InRange(evalOpacityLow, 0.0, 100.0);
        Assert.InRange(evalOpacityHigh, 0.0, 100.0);

        // 5. Hold interpolation stays constant until next keyframe frame, then steps cleanly
        var holdProp = new AnimatedProperty(AnimatedPropertyType.Rotation);
        holdProp.AddOrUpdateKeyframe(0, 15.0, KeyframeInterpolation.Hold);
        holdProp.AddOrUpdateKeyframe(30, 90.0, KeyframeInterpolation.Linear);
        Assert.Equal(15.0, AnimationEvaluator.Evaluate(holdProp, 0.0, 0.0), 5);
        Assert.Equal(15.0, AnimationEvaluator.Evaluate(holdProp, 15.0, 0.0), 5);
        Assert.Equal(15.0, AnimationEvaluator.Evaluate(holdProp, 29.99, 0.0), 5);
        Assert.Equal(90.0, AnimationEvaluator.Evaluate(holdProp, 30.0, 0.0), 5);
    }

    [Fact]
    public async Task Phase10_LegacyJsonWithoutTangents_UpgradesSmoothlyAndRoundTripsTangentModesAndHold()
    {
        var serializer = new JsonProjectSerializer();
        var projectId = Guid.NewGuid();
        var compId = Guid.NewGuid();
        var layerId = Guid.NewGuid();
        var kf1Id = Guid.NewGuid();
        var kf2Id = Guid.NewGuid();

        // Legacy JSON document with NO inHandle, NO outHandle, and NO tangentMode fields on keyframes
        var legacyJson = $$"""
        {
          "formatVersion": 1,
          "projectId": "{{projectId}}",
          "name": "Legacy Pre-Phase10 Project",
          "createdAt": "2026-01-01T00:00:00+00:00",
          "modifiedAt": "2026-01-01T00:00:00+00:00",
          "activeCompositionId": "{{compId}}",
          "compositions": [
            {
              "compositionId": "{{compId}}",
              "name": "Legacy Comp",
              "width": 1920,
              "height": 1080,
              "frameRate": 30,
              "durationSeconds": 5,
              "layers": [
                {
                  "layerId": "{{layerId}}",
                  "name": "Legacy Box",
                  "layerType": "Solid",
                  "isVisible": true,
                  "isLocked": false,
                  "opacity": 100,
                  "blendMode": "Normal",
                  "startTimeSeconds": 0,
                  "durationSeconds": 5,
                  "animatedProperties": [
                    {
                      "propertyType": "PositionX",
                      "keyframes": [
                        { "keyframeId": "{{kf1Id}}", "frame": 0, "value": 200, "interpolation": "EaseInOut" },
                        { "keyframeId": "{{kf2Id}}", "frame": 30, "value": 1200, "interpolation": "Linear" }
                      ]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var deserialized = serializer.Deserialize(legacyJson);
        Assert.True(deserialized.IsSuccess, deserialized.ErrorMessage);

        var restoredLayer = deserialized.Project!.Compositions[0].FindLayer(layerId)!;
        var posProp = restoredLayer.GetAnimatedProperty(AnimatedPropertyType.PositionX)!;
        var k1 = posProp.FindKeyframe(kf1Id)!;
        var k2 = posProp.FindKeyframe(kf2Id)!;

        // Legacy keyframes upgraded smoothly with valid default tangent handles and Unified mode
        Assert.NotNull(k1.InHandle);
        Assert.NotNull(k1.OutHandle);
        Assert.Equal(BezierHandle.EasyEaseOut, k1.OutHandle);
        Assert.Equal(TangentMode.Unified, k1.TangentMode);
        Assert.NotNull(k2.InHandle);
        Assert.Equal(BezierHandle.LinearIn, k2.InHandle);

        // Now save & reload custom Bezier tangents, Broken tangent mode, and Hold interpolation
        var session = CreateSession(out _, out _);
        var layer = session.AddLayer(LayerType.Shape, "Phase10 Curves");
        var a = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 0, 100, KeyframeInterpolation.Bezier);
        var b = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 30, 800, KeyframeInterpolation.Hold);
        session.UpdateKeyframeInterpolation(
            layer.LayerId,
            AnimatedPropertyType.PositionX,
            a.KeyframeId,
            KeyframeInterpolation.Bezier,
            new BezierHandle(0.62, 0.85),
            new BezierHandle(0.28, -0.25),
            TangentMode.Broken);

        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_p10_{Guid.NewGuid():N}.motionstudio");
        try
        {
            Assert.True((await session.SaveProjectAsAsync(tempFile)).IsSuccess);
            var reopened = CreateSession(out _, out _);
            Assert.True((await reopened.OpenProjectAsync(tempFile)).IsSuccess);

            var p = reopened.ActiveComposition!.FindLayer(layer.LayerId)!.GetAnimatedProperty(AnimatedPropertyType.PositionX)!;
            var ra = p.FindKeyframe(a.KeyframeId)!;
            var rb = p.FindKeyframe(b.KeyframeId)!;

            Assert.Equal(KeyframeInterpolation.Bezier, ra.Interpolation);
            Assert.Equal(TangentMode.Broken, ra.TangentMode);
            Assert.Equal(0.62, ra.InHandle!.X, 3);
            Assert.Equal(0.85, ra.InHandle!.Y, 3);
            Assert.Equal(0.28, ra.OutHandle!.X, 3);
            Assert.Equal(-0.25, ra.OutHandle!.Y, 3);
            Assert.Equal(KeyframeInterpolation.Hold, rb.Interpolation);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void Phase10_TangentEditsAndMultiKeyframeBatchOperations_SupportAtomicUndoRedoAndRespectLayerLock()
    {
        var session = CreateSession(out var undoRedo, out _);
        var layer = session.AddLayer(LayerType.Shape, "Batch Curves");

        var kx0 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 0, 100.0);
        var kx30 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 30, 500.0);
        var ky0 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionY, 0, 200.0);
        undoRedo.Clear();

        // 1. Atomic CommitKeyframeTangents + Undo/Redo
        var initT = new KeyframeTangentChange(AnimatedPropertyType.PositionX, kx0.KeyframeId, kx0.Interpolation, kx0.EffectiveInHandle, kx0.EffectiveOutHandle, kx0.TangentMode);
        var finalT = new KeyframeTangentChange(AnimatedPropertyType.PositionX, kx0.KeyframeId, KeyframeInterpolation.Bezier, new BezierHandle(0.6, 0.9), new BezierHandle(0.2, 0.1), TangentMode.Broken);
        session.CommitKeyframeTangents(layer.LayerId, [initT], [finalT]);

        Assert.Equal(KeyframeInterpolation.Bezier, kx0.Interpolation);
        Assert.Equal(TangentMode.Broken, kx0.TangentMode);
        Assert.Equal(0.2, kx0.OutHandle!.X, 3);

        Assert.True(undoRedo.Undo());
        Assert.Equal(KeyframeInterpolation.Linear, kx0.Interpolation);
        Assert.Equal(TangentMode.Unified, kx0.TangentMode);

        Assert.True(undoRedo.Redo());
        Assert.Equal(KeyframeInterpolation.Bezier, kx0.Interpolation);
        Assert.Equal(TangentMode.Broken, kx0.TangentMode);

        // 2. Batch easing preset across multiple properties in ONE undo step
        var targets = new[]
        {
            (AnimatedPropertyType.PositionX, kx0.KeyframeId),
            (AnimatedPropertyType.PositionY, ky0.KeyframeId)
        };
        session.BatchUpdateKeyframeInterpolation(layer.LayerId, targets, KeyframeInterpolation.Hold);
        Assert.Equal(KeyframeInterpolation.Hold, kx0.Interpolation);
        Assert.Equal(KeyframeInterpolation.Hold, ky0.Interpolation);
        Assert.True(undoRedo.Undo());
        Assert.Equal(KeyframeInterpolation.Bezier, kx0.Interpolation);
        Assert.Equal(KeyframeInterpolation.Linear, ky0.Interpolation);

        // 3. Atomic multi-keyframe batch move & batch remove + Undo/Redo
        var initMove = new[]
        {
            new KeyframeTransformDelta(AnimatedPropertyType.PositionX, kx30.KeyframeId, 30, 500.0),
            new KeyframeTransformDelta(AnimatedPropertyType.PositionY, ky0.KeyframeId, 0, 200.0)
        };
        var finalMove = new[]
        {
            new KeyframeTransformDelta(AnimatedPropertyType.PositionX, kx30.KeyframeId, 45, 650.0),
            new KeyframeTransformDelta(AnimatedPropertyType.PositionY, ky0.KeyframeId, 15, 320.0)
        };
        session.CommitBatchMoveKeyframes(layer.LayerId, initMove, finalMove);
        Assert.Equal(45, kx30.Frame);
        Assert.Equal(650.0, kx30.Value);
        Assert.Equal(15, ky0.Frame);
        Assert.Equal(320.0, ky0.Value);

        Assert.True(undoRedo.Undo());
        Assert.Equal(30, kx30.Frame);
        Assert.Equal(0, ky0.Frame);

        Assert.Equal(2, session.BatchRemoveKeyframes(layer.LayerId, targets));
        Assert.Single(layer.GetAnimatedProperty(AnimatedPropertyType.PositionX)!.Keyframes);
        Assert.Empty(layer.GetAnimatedProperty(AnimatedPropertyType.PositionY)!.Keyframes);
        Assert.True(undoRedo.Undo());
        Assert.Equal(2, layer.GetAnimatedProperty(AnimatedPropertyType.PositionX)!.Keyframes.Count);
        Assert.Single(layer.GetAnimatedProperty(AnimatedPropertyType.PositionY)!.Keyframes);

        // 4. Locking the layer blocks all tangent and batch keyframe edits
        session.SetLayerLocked(layer.LayerId, true);
        session.BatchUpdateKeyframeInterpolation(layer.LayerId, targets, KeyframeInterpolation.Hold);
        Assert.NotEqual(KeyframeInterpolation.Hold, ky0.Interpolation);
        Assert.Equal(0, session.BatchRemoveKeyframes(layer.LayerId, targets));
        Assert.Equal(2, layer.GetAnimatedProperty(AnimatedPropertyType.PositionX)!.Keyframes.Count);
    }
}
