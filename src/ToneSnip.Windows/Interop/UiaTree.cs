using System.Diagnostics;
using System.Runtime.InteropServices;
using ToneSnip.Core.Geometry;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace ToneSnip.Windows.Interop;

/// <summary>
/// The parts of a window that has no child windows (Firefox, a WinUI or WPF app), read from its UI Automation tree:
/// the panes, lists and pages <see cref="UiParts"/> picks, as screen rectangles for <see cref="WindowLayers.WithParts"/>.
/// <para>Unlike <see cref="WindowFinder.Layers"/> this asks the other process, which can be slow or hung, so it is
/// bounded three ways and must run off the UI thread: every call into the app times out after
/// <see cref="CallTimeoutMs"/>, the walk stops after <see cref="BudgetMs"/> in all, and it reads at most
/// <see cref="MaxExpanded"/> elements' children. The walk is breadth-first, so what a budget cuts off is the
/// deepest and smallest parts, never the outer panes.</para>
/// <para>The first query makes the app build its accessibility tree, which a browser keeps up to date from then on
/// at some cost to itself; so this is only asked of a window whose child windows offer no parts.</para>
/// </summary>
public static unsafe class UiaTree
{
    public const uint CallTimeoutMs = 250;
    public const int BudgetMs = 400, MaxExpanded = 150, MaxDepth = 12, MaxChildren = 200;

    /// <summary>The parts inside <paramref name="frame"/>, the window's visible frame; empty when the app exposes none,
    /// refuses (an elevated window) or does not answer in time. <paramref name="note"/> says what was read, for the
    /// log. Never throws. Any thread but the UI thread.</summary>
    public static List<IntRect> Parts(IntPtr hwnd, IntRect frame, out string note)
    {
        var parts = new List<IntRect>();
        var watch = Stopwatch.StartNew();
        int expanded = 0, seen = 0;
        string ended = "whole tree";
        IUIAutomation2* uia = null;
        IUIAutomationCacheRequest* cache = null;
        IUIAutomationCondition* view = null;
        // Elements still to expand; pointers, which a generic collection cannot hold, carried as IntPtr. Each one queued
        // holds a reference, released once it is expanded or skipped, and the finally releases any left.
        var queue = new Queue<(IntPtr Element, int Depth)>();
        try
        {
            CUIAutomation8.CreateInstance(out uia).ThrowOnFailure();
            uia->ConnectionTimeout = CallTimeoutMs;
            uia->TransactionTimeout = CallTimeoutMs;
            cache = uia->CreateCacheRequest();
            cache->AddProperty(UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId);
            cache->AddProperty(UIA_PROPERTY_ID.UIA_ControlTypePropertyId);
            cache->AddProperty(UIA_PROPERTY_ID.UIA_IsOffscreenPropertyId);
            view = uia->ControlViewCondition;

            queue.Enqueue(((IntPtr)uia->ElementFromHandleBuildCache((HWND)hwnd, cache), 0));
            while (queue.Count > 0)
            {
                (IntPtr next, int depth) = queue.Dequeue();
                var element = (IUIAutomationElement*)next;
                if (expanded >= MaxExpanded) { ended = $"stopped at {MaxExpanded} elements read"; ComPtr.Release(ref element); continue; }
                if (watch.ElapsedMilliseconds >= BudgetMs) { ended = $"stopped at {BudgetMs} ms"; ComPtr.Release(ref element); continue; }
                expanded++;
                IUIAutomationElementArray* children = null;
                try
                {
                    children = element->FindAllBuildCache(TreeScope.TreeScope_Children, view, cache);
                    int count = children == null ? 0 : Math.Min(children->Length, MaxChildren);
                    for (int i = 0; i < count; i++)
                    {
                        IUIAutomationElement* child = children->GetElement(i);
                        bool queued = false;
                        try
                        {
                            seen++;
                            RECT r = child->CachedBoundingRectangle;
                            var e = new UiElement(IntRect.FromLtrb(r.left, r.top, r.right, r.bottom), (int)child->CachedControlType, child->CachedIsOffscreen);
                            if (UiParts.IsPart(e, frame)) parts.Add(e.Bounds);
                            if (depth + 1 < MaxDepth && UiParts.HasPartsInside(e, frame)) { queue.Enqueue(((IntPtr)child, depth + 1)); queued = true; }
                        }
                        finally { if (!queued) ComPtr.Release(ref child); }
                    }
                }
                catch (COMException) { ended = "some elements did not answer"; }   // gone, or timed out: its siblings may still answer
                finally { ComPtr.Release(ref children); ComPtr.Release(ref element); }
            }
        }
        catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException or TimeoutException)
        {
            ended = "failed: " + e.Message;
        }
        finally
        {
            while (queue.Count > 0) { var left = (IUIAutomationElement*)queue.Dequeue().Element; ComPtr.Release(ref left); }
            ComPtr.Release(ref view);
            ComPtr.Release(ref cache);
            ComPtr.Release(ref uia);
        }
        note = $"{parts.Count} parts from {seen} elements ({expanded} read) in {watch.ElapsedMilliseconds} ms, {ended}";
        return parts;
    }
}
