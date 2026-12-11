using System;
using System.Globalization;
using CONVRGENCE_TrueGear;
using TrueGearSDK;
using TrueGearSDK.SimpleJSON;

namespace MyTrueGear;

public class TrueGearMod
{
    // All callers use the player from the most recent initialization.
    private static TrueGearPlayer player;

    // Destinations for one belt row, in front 0..3 and back 100..103 order.
    // Other rows add four to each address. The layout includes the offsets
    // across row boundaries used by the released 315-degree effect.
    private static readonly int[,] ShakePositions =
    {
        {   0,   1,   2,   3, 100, 101, 102, 103 },
        { 100,   0,   1,   2, 101, 102, 103,   3 },
        { 101, 100,   0,   1, 102, 103,   3,   2 },
        { 102, 101, 100,   0, 103,   3,   2,   1 },
        { 103, 102, 101, 100,   3,   2,   1,   0 },
        {   2, 103, 102, 101,   2,   1,   0, 101 },
        {   2,   3, 103, 102,   1,   0, 100, 101 },
        {   2,   3,   4, 103,   0,  99, 100, 101 }
    };

    // Raised hits from the upper front row have their own edge routing.
    // A negative value means there is no active motor for that input.
    private static readonly int[,] RaisedFrontEdge =
    {
        { -1,  -1,  -1,  -1 },
        { -1, 103, 102, 101 },
        { -1,  -1, 103, 102 },
        { -1,  -1,   0, 103 },
        { -1,  -1,   0,   1 },
        { -1,  -1,   0,   1 },
        { -1,  -1,   0,   1 },
        { -1,  -1,   0,   1 }
    };

    public TrueGearMod()
    {
        player = new TrueGearPlayer("2609610", "CONVRGENCE");
        player.PreSeekEffect("DirectionalDamage");
        player.PreSeekEffect("PlayerDamage");
        player.Start();
    }

    public void Play(string Event)
    {
        Plugin.Logger?.LogInfo(Event);
        player.SendPlay(Event);
    }

    public void PlayAngle(string tmpEvent, float tmpAngle, float tmpVertical)
    {
        string displayedAngle = tmpAngle.ToString("0.#####", CultureInfo.InvariantCulture);
        Plugin.Logger?.LogInfo(tmpEvent + " | directionAngle=" + displayedAngle);

        try
        {
            var template = player.FindEffectByUuid(tmpEvent);
            var json = (JSONObject)template.ToJsonObject().Clone();
            var effect = EffectObject.ToObject(json);
            float degreesFromBoundary = ((tmpAngle - 22.5f) % 360f + 360f) % 360f;
            int sector = ((int)(degreesFromBoundary / 45f) + 1) % 8;
            int verticalOffset = tmpVertical > 0.1f ? -4 : tmpVertical < -0.5f ? 8 : 0;

            foreach (var track in effect.trackList)
            {
                switch (track.action_type)
                {
                    case ActionType.Shake:
                        track.index = RotateShake(track.index, sector, verticalOffset);
                        break;
                    case ActionType.Electrical:
                        track.index = SelectElectrodes(track.index.Length, sector);
                        break;
                }
            }
            player.SendPlayEffectByContent(effect);
        }
        catch (Exception error)
        {
            player.SendPlay(tmpEvent);
            Plugin.Logger?.LogError(error);
        }
    }

    private static int[] RotateShake(int[] positions, int sector, int verticalOffset)
    {
        var result = new int[positions.Length];
        int count = 0;
        foreach (int position in positions)
        {
            bool back = position >= 100;
            int panelPosition = back ? position - 100 : position;
            if ((uint)panelPosition >= 20)
                continue;

            int column = panelPosition % 4;
            int rowOffset = panelPosition - column + verticalOffset;
            int destination = rowOffset < 0
                ? (back ? -1 : RaisedFrontEdge[sector, column])
                : ShakePositions[sector, back ? column + 4 : column] + rowOffset;

            if (destination is >= 0 and < 20 or >= 100 and < 120)
                result[count++] = destination;
        }
        if (count != result.Length)
            Array.Resize(ref result, count);
        return result;
    }

    private static int[] SelectElectrodes(int count, int sector)
    {
        if (count == 0)
            return Array.Empty<int>();
        if (sector is 0 or 1 or 4 or 5)
            return new[] { 0, 100 };

        var result = new int[count];
        if (sector is 6 or 7)
            Array.Fill(result, 100);
        return result;
    }
}
