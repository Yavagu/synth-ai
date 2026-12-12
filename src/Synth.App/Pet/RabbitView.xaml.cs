using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Synth.Pet;

public enum PetState { Idle, Loading, Listening, Transcribing, Thinking, Responding, Speaking, Done, Error }

public partial class RabbitView : UserControl
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(PetState), typeof(RabbitView),
        new PropertyMetadata(PetState.Idle, (sender, _) => ((RabbitView)sender).UpdatePose()));

    public PetState State
    {
        get => (PetState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public RabbitView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                // There is no rendering callback or idle timer while tucked away in the tray.
                StopCycles();
                return;
            }
            UpdatePose();
            if (!SystemParameters.ClientAreaAnimation) return;
            Breath.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Cycle((0, 1), (1420, 1.018), (3120, 1)));
            Blink.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Cycle(
                (0, 1), (2810, 1), (2890, .09), (2990, 1), (6840, 1), (6920, .09),
                (7010, 1), (7130, 1), (7210, .09), (7310, 1), (8630, 1)));
        };
    }

    private void StopCycles()
    {
        Breath.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Blink.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LeftEarFlick.BeginAnimation(RotateTransform.AngleProperty, null);
        RightEarFlick.BeginAnimation(RotateTransform.AngleProperty, null);
        Nod.BeginAnimation(TranslateTransform.YProperty, null);
        Mouth.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    private void UpdatePose()
    {
        if (!IsVisible || !IsInitialized) return;
        bool listening = State == PetState.Listening;
        bool thinking = State is PetState.Loading or PetState.Thinking or PetState.Transcribing;
        bool talking = State is PetState.Speaking or PetState.Responding;
        bool sad = State == PetState.Error;

        void Turn(RotateTransform bone, double angle) =>
            Motion.Move(bone, RotateTransform.AngleProperty, angle);

        void Shift(TranslateTransform bone, double x, double y)
        {
            Motion.Move(bone, TranslateTransform.XProperty, x);
            Motion.Move(bone, TranslateTransform.YProperty, y);
        }

        Turn(Tilt, listening ? 5 : thinking ? -6 : sad ? -4 : 0);
        Turn(LeftEarPose, listening ? 16 : thinking ? -14 : sad ? -24 : 0);
        Turn(RightEarPose, listening ? -13 : thinking ? -4 : sad ? 22 : 0);
        Shift(Gaze, thinking ? 3.6 : 0, thinking ? -5 : sad ? 3 : listening ? -1.5 : 0);
        Shift(LeftPaw, thinking ? 15 : 0, thinking ? -22 : 0);
        Turn(LeftPawAngle, thinking ? -76 : 0);
        Shift(RightPaw, listening ? 21 : talking ? 8 : 0, listening ? -27 : talking ? -8 : 0);
        Turn(RightPawAngle, listening ? -127 : talking ? -82 : 0);
        Motion.Move(Mouth, ScaleTransform.ScaleYProperty, talking ? .62 : listening ? .32 : State == PetState.Done ? .9 : 0);

        if (!SystemParameters.ClientAreaAnimation)
        {
            StopCycles();
            return;
        }
        LeftEarFlick.BeginAnimation(RotateTransform.AngleProperty, listening
            ? Motion.Cycle((0, 0), (100, -7), (210, 1), (350, -4), (510, 0), (1820, 0))
            : Motion.Cycle((0, 0), (3670, 0), (3820, -6), (4020, 1.7), (4370, 0)));
        RightEarFlick.BeginAnimation(RotateTransform.AngleProperty, talking
            ? Motion.Cycle((0, 0), (280, 5), (550, 0), (880, 0))
            : Motion.Cycle((0, 0), (1580, 0), (1700, 6), (1840, -2), (2110, 0), (5040, 0)));
        Nod.BeginAnimation(TranslateTransform.YProperty, talking
            ? Motion.Cycle((0, 0), (210, 2), (490, -.8), (830, 0))
            : thinking ? Motion.Cycle((0, 0), (1200, -3), (2740, 0)) : null);
        if (talking)
            Mouth.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Cycle(
                (0, .55), (120, .99), (240, .1), (360, .71), (490, .15),
                (610, .9), (750, .35), (820, .69), (940, .05), (1100, .05), (1210, .55)));
    }
}

internal static class Motion
{
    public static void Move(Animatable target, DependencyProperty property, double value)
    {
        var previous = (double)target.GetValue(property);
        target.BeginAnimation(property, null);
        target.SetValue(property, value);
        if (previous == value || !SystemParameters.ClientAreaAnimation) return;
        target.BeginAnimation(property, new DoubleAnimation(previous, value, TimeSpan.FromMilliseconds(235))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    public static DoubleAnimationUsingKeyFrames Cycle(params (int Time, double Value)[] steps)
    {
        var animation = Frames(steps);
        animation.RepeatBehavior = RepeatBehavior.Forever;
        Timeline.SetDesiredFrameRate(animation, 24);
        return animation;
    }

    public static DoubleAnimationUsingKeyFrames Frames(params (int Time, double Value)[] steps)
    {
        var animation = new DoubleAnimationUsingKeyFrames();
        foreach (var (time, value) in steps)
            animation.KeyFrames.Add(new SplineDoubleKeyFrame(value, TimeSpan.FromMilliseconds(time),
                new KeySpline(.32, .08, .28, 1)));
        return animation;
    }
}

