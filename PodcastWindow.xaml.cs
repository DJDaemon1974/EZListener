using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using EZListener.Core;

namespace EZListener;

/// <summary>Lists the podcast episodes (newest first) and hands the chosen one to the player.</summary>
public partial class PodcastWindow : Window
{
    private const int PageSize = 40;

    private readonly PlayerCore _core;
    private readonly ObservableCollection<PodcastEpisode> _episodes = [];
    private string _search = "";
    private bool _loading;
    private int _request;

    public PodcastWindow(PlayerCore core)
    {
        _core = core;
        InitializeComponent();
        EpisodeList.ItemsSource = _episodes;
        Loaded += async (_, _) => await LoadAsync(reset: true);
    }

    private async Task LoadAsync(bool reset)
    {
        if (_loading && !reset) return;
        var request = ++_request;
        _loading = true;
        if (reset) _episodes.Clear();
        StatusText.Text = "Loading…";
        MoreButton.IsEnabled = false;
        try
        {
            var page = await _core.Api.PodcastsAsync(PageSize, _episodes.Count, _search);
            if (request != _request) return;
            foreach (var episode in page)
                if (_episodes.All(e => e.TrackID != episode.TrackID || e.TrackID == 0))
                    _episodes.Add(episode);

            MoreButton.IsEnabled = page.Count >= PageSize;
            StatusText.Text = _episodes.Count == 0
                ? "No episodes found."
                : $"{_episodes.Count} episodes" + (page.Count >= PageSize ? " (more available)" : "");
        }
        catch (ApiException e)
        {
            if (request == _request)
                StatusText.Text = e.RetryAfter > 0 ? $"{e.Message} Try again in {e.RetryAfter} s." : e.Message;
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            if (request == _request) StatusText.Text = "Could not reach the API: " + e.Message;
        }
        finally
        {
            if (request == _request) _loading = false;
        }
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        _search = SearchBox.Text.Trim();
        await LoadAsync(reset: true);
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Search_Click(sender, e);
    }

    private async void More_Click(object sender, RoutedEventArgs e) => await LoadAsync(reset: false);

    private void Episode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var episode = EpisodeList.SelectedItem as PodcastEpisode;
        PlayButton.IsEnabled = episode is not null;
        ShowDetails(episode);
    }

    /// <summary>
    /// The description, show notes and playlist. The first two are HTML from the API: they go
    /// through the SafeHtml whitelist and are built as WPF elements, never handed to a browser.
    /// </summary>
    private void ShowDetails(PodcastEpisode? episode)
    {
        var doc = HtmlFlow.NewDocument(this);
        if (episode is not null)
        {
            var dim = (Brush)FindResource("DimBrush");
            HtmlFlow.Append(doc, episode.About);
            if (!string.IsNullOrWhiteSpace(episode.ShowNotes))
            {
                HtmlFlow.AppendHeading(doc, "SHOW NOTES", dim);
                HtmlFlow.Append(doc, episode.ShowNotes);
            }
            if (!string.IsNullOrWhiteSpace(episode.PlayList))
            {
                HtmlFlow.AppendHeading(doc, "PLAYLIST", dim);
                var entries = PlaylistEntry.Parse(episode.PlayList, episode.Length);
                if (entries.Count == 0) HtmlFlow.Append(doc, episode.PlayList);
                else
                {
                    var lcd = (Brush)FindResource("LcdDimBrush");
                    var mono = (FontFamily)FindResource("LcdFont");
                    foreach (var entry in entries)
                    {
                        var stamp = entry.At.TotalHours >= 1 ? entry.At.ToString(@"h\:mm\:ss") : entry.At.ToString(@"mm\:ss");
                        doc.Blocks.Add(new Paragraph
                        {
                            Margin = new Thickness(0),
                            Inlines =
                            {
                                new Run(stamp + "  ") { Foreground = lcd, FontFamily = mono },
                                new Run(entry.Text),
                            },
                        });
                    }
                }
            }
        }
        DetailView.Document = doc;
    }

    private void Episode_DoubleClick(object sender, MouseButtonEventArgs e) => PlaySelected();

    private void Episode_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) PlaySelected();
    }

    private void Play_Click(object sender, RoutedEventArgs e) => PlaySelected();

    private void PlaySelected()
    {
        if (EpisodeList.SelectedItem is not PodcastEpisode episode) return;
        _core.PlayEpisode(episode);
        StatusText.Text = $"Playing: {episode.Title}";
    }
}
