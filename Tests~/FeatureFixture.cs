using System;
using UnityEngine;

public class FeatureFixture : ScriptableObject
{
    [Serializable] public class Entry
    {
        public string text;
        [SerializeReference] public Entry next;
    }

    [SerializeReference] public Entry first;
    [SerializeReference] public Entry shared;
    public ScriptableObject other;
    public int[] ordered;
}
