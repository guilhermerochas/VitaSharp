using System.Numerics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>Which cards lie on the table ("Cartoes na mesa" of the "Ambiente AR virtual" window).</summary>
public enum ArCardSet
{
    All, None, OnlySelected,
}

/// <summary>One card as the window shows it; <paramref name="HalfWidth"/> and <paramref name="HalfHeight"/> are half its
/// size on the table (metres, the picture's proportions).</summary>
public readonly record struct ArCardView(int Number, float X, float Y, float Rotation, bool OnTable, string Face,
    float HalfWidth = ArScene.CardSize / 2, float HalfHeight = ArScene.CardSize / 2);

/// <summary>What the "Ambiente AR virtual" window draws: the cards, the selected one, the Vita's pose and goal and the
/// background.</summary>
public sealed record ArTableSnapshot(IReadOnlyList<ArCardView> Cards, int Selected, ArPose Pose, ArPose Goal, ArBackground Background);

/// <summary>
/// The operations of the "Ambiente AR virtual" window (approved prototype v3): mark which cards stay on the table (one by
/// one, all, none, only the selected one), select a card, drag it, turn it 15 degrees, point the Vita at it, set the
/// Vita's distance and the background; and the view of the table from above. Thread-safe like the rest of the class.
/// </summary>
public sealed partial class ArEnvironment
{
    /// <summary>"Girar 15°".</summary>
    public const float RotateStep = 15f * MathF.PI / 180f;
    /// <summary>"Olhar para o cartao selecionado": the pose of the prototype's lookAtCard.</summary>
    public const float LookElevation = 1.15f, LookDistance = 0.27f;

    private int _selected = 1;

    /// <summary>The selected card (1-6).</summary>
    public int Selected
    {
        get
        {
            lock (_lock)
            {
                return _selected;
            }
        }
    }

    /// <summary>Everything the window draws, copied under the lock.</summary>
    public ArTableSnapshot Snapshot()
    {
        lock (_lock)
        {
            var cards = new List<ArCardView>(_scene.Cards.Count);
            foreach (ArCard card in _scene.Cards)
            {
                cards.Add(new ArCardView(card.Number, card.X, card.Y, card.Rotation, card.OnTable, card.Face.Source, card.Face.HalfWidth, card.Face.HalfHeight));
            }

            return new ArTableSnapshot(cards, _selected, _pose, _goal, _scene.Background);
        }
    }

    public void Select(int number)
    {
        lock (_lock)
        {
            if (_scene.Cards.Any(c => c.Number == number))
            {
                _selected = number;
            }
        }
    }

    /// <summary>Puts one card on the table or takes it off.</summary>
    public void SetOnTable(int number, bool onTable)
    {
        EditCard(number, card => card.OnTable = onTable);
    }

    /// <summary>"Todos na mesa" / "Nenhum" / "So o selecionado".</summary>
    public void ShowCards(ArCardSet set)
    {
        EditScene(scene =>
        {
            foreach (ArCard card in scene.Cards)
            {
                card.OnTable = set == ArCardSet.All || (set == ArCardSet.OnlySelected && card.Number == _selected);
            }
        });
        Log.Info($"AR cards: cards on the table: {set}");
    }

    /// <summary>"Girar 15°": turns the selected card counter-clockwise seen from above.</summary>
    public void RotateSelected(float radians = RotateStep)
    {
        EditCard(Selected, card => card.Rotation = MathF.IEEERemainder(card.Rotation + radians, 2 * MathF.PI));
    }

    /// <summary>Drags card <paramref name="number"/> to table point (x, y), kept inside the table.</summary>
    public void MoveCard(int number, float x, float y)
    {
        EditCard(number, card =>
        {
            card.X = Math.Clamp(x, -CardLimitX, CardLimitX);
            card.Y = Math.Clamp(y, -CardLimitY, CardLimitY);
        });
    }

    /// <summary>The topmost card on the table at table point (x, y), 0 = none.</summary>
    public int CardAt(float x, float y)
    {
        lock (_lock)
        {
            for (int i = _scene.Cards.Count - 1; i >= 0; i--)
            {
                ArCard card = _scene.Cards[i];
                if (card.OnTable && Covers(card, new Vector2(x, y)))
                {
                    return card.Number;
                }
            }

            return 0;
        }
    }

    /// <summary>"Olhar para o cartao selecionado": the Vita moves over the selected card, if it is on the table.</summary>
    public void LookAtSelected()
    {
        lock (_lock)
        {
            ArCard card = _scene.Card(_selected);
            if (!card.OnTable)
            {
                return;
            }

            _goal = _goal with { TargetX = card.X, TargetY = card.Y, Elevation = LookElevation, Distance = LookDistance, Roll = 0f };
            ClampGoalLocked();
        }
    }

    /// <summary>"Distancia ate a mesa" (metres, within the pose's limits).</summary>
    public void SetDistance(float metres)
    {
        lock (_lock)
        {
            _goal = _goal with { Distance = metres };
            ClampGoalLocked();
        }
    }

    /// <summary>"Fundo": dark or a plain room.</summary>
    public void SetBackground(ArBackground background)
    {
        EditScene(scene => scene.Background = background);
        Log.Info($"AR cards: background {background}");
    }

    private void EditCard(int number, Action<ArCard> edit)
    {
        EditScene(scene =>
        {
            ArCard? card = scene.Cards.FirstOrDefault(c => c.Number == number);
            if (card != null)
            {
                edit(card);
            }
        });
    }

    // ------------------------------------------------------------------ the view from above

    /// <summary>The camera of the view from above: straight down over the table's centre, high enough for the whole
    /// table plus a margin in a <paramref name="width"/> x <paramref name="height"/> picture.</summary>
    public static ArPose TopViewPose(int width, int height)
    {
        float tan = MathF.Tan(ArRenderer.VerticalFovDegrees * MathF.PI / 360f);
        float aspect = width / (float)Math.Max(1, height);
        float distance = MathF.Max(0.78f / (tan * aspect), 0.52f / tan);
        return new ArPose(0f, 0f, 0f, MathF.PI / 2, distance, 0f);
    }

    /// <summary>Table point (x, y) to pixel of the view from above.</summary>
    public static Vector2 TopViewPixel(float x, float y, int width, int height)
    {
        float scale = ArRenderer.FocalPixels(height) / TopViewPose(width, height).Distance;
        return new Vector2(width / 2f + x * scale, height / 2f - y * scale);
    }

    /// <summary>Pixel of the view from above to table point.</summary>
    public static Vector2 TopViewPoint(float px, float py, int width, int height)
    {
        float scale = ArRenderer.FocalPixels(height) / TopViewPose(width, height).Distance;
        return new Vector2((px - width / 2f) / scale, (height / 2f - py) / scale);
    }

    /// <summary>Renders the table seen from above (the window's "De cima" view) into <paramref name="rgba"/>.</summary>
    public void RenderTopView(Span<byte> rgba, int width, int height)
    {
        lock (_lock)
        {
            ArRenderer.Render(_scene, TopViewPose(width, height), rgba, width, height);
        }
    }
}
