using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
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
}
