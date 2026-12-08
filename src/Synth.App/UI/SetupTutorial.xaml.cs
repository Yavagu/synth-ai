using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace Synth.UI;

public partial class SetupTutorial : UserControl
{
    private string? _animation;

    public SetupTutorial()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    public void ShowExtension(string path)
    {
        FolderExample.Text = path;
        ExtensionGuide.Visibility = Visibility.Visible;
        MicrophoneGuide.Visibility = Visibility.Collapsed;
        _animation = "ExtensionAnimation";
        UpdateAnimation();
    }

    public void ShowMicrophone(string service)
    {
        string origin = service == "Gemini" ? "gemini.google.com" : "chatgpt.com";
        MicAddress.Text = origin;
        MicPrompt.Text = origin + " wants to use your microphone";
        ExtensionGuide.Visibility = Visibility.Collapsed;
        MicrophoneGuide.Visibility = Visibility.Visible;
        _animation = "MicrophoneAnimation";
        UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        foreach (string name in new[] { "ExtensionAnimation", "MicrophoneAnimation" })
            ((Storyboard)Resources[name]).Remove(this);
        if (IsVisible && _animation != null && SystemParameters.ClientAreaAnimation)
            ((Storyboard)Resources[_animation]).Begin(this, true);
    }
}
