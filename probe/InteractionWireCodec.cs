using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Controllers;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.Gameplay.Socializing;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int WireLimit = 1048576;
        private const int WireCollectionLimit = 4096;
        private const int WireNodeLimit = 32768;
        private const string WireInteractionVersion = "TS3IW4";
        private const BindingFlags WireFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static int sWireAllocationSupport;

        [Serializable]
        private sealed class WireAllocationProbe { public int Value = 0; }

        private sealed class WireWriter
        {
            public readonly StringBuilder Text = new StringBuilder();
            public readonly List<object> Seen = new List<object>();
            public int Nodes;
            public void Token(string value)
            {
                if (value == null) throw new InvalidOperationException("null wire token");
                for (int i = 0; i < value.Length; i++) if (value[i] > 127) throw new InvalidOperationException("wire token must be ASCII");
                if (Text.Length + value.Length + 16 > WireLimit) throw new InvalidOperationException("interaction payload exceeds 1 MiB");
                Text.Append(value.Length.ToString(CultureInfo.InvariantCulture)); Text.Append(':'); Text.Append(value);
            }
            public void Count(int value) { Token(value.ToString(CultureInfo.InvariantCulture)); }
        }

        private sealed class WireReader
        {
            private readonly string mText;
            private int mPosition;
            public int Nodes;
            public readonly Dictionary<int, object> Objects = new Dictionary<int, object>();
            public WireReader(string text)
            {
                if (text == null || text.Length > WireLimit) throw new InvalidOperationException("invalid interaction payload size");
                for (int i = 0; i < text.Length; i++) if (text[i] > 127) throw new InvalidOperationException("interaction payload is not ASCII");
                mText = text;
            }
            public string Token()
            {
                int length = 0, digits = 0;
                while (mPosition < mText.Length && mText[mPosition] != ':')
                {
                    char c = mText[mPosition++];
                    if (c < '0' || c > '9' || ++digits > 7) throw new InvalidOperationException("invalid wire token length");
                    length = checked(length * 10 + c - '0');
                }
                if (digits == 0 || mPosition >= mText.Length || length > WireLimit) throw new InvalidOperationException("truncated wire length");
                mPosition++;
                if (length > mText.Length - mPosition) throw new InvalidOperationException("truncated wire token");
                string value = mText.Substring(mPosition, length); mPosition += length; return value;
            }
            public int Count(int limit)
            {
                int value = Int32.Parse(Token(), CultureInfo.InvariantCulture);
                if (value < 0 || value > limit) throw new InvalidOperationException("wire collection exceeds limit");
                return value;
            }
            public void End() { if (mPosition != mText.Length) throw new InvalidOperationException("trailing interaction payload data"); }
        }

        private sealed class WireFieldValue
        {
            public string Owner;
            public string Name;
            public object Value;
        }

        private sealed class WireWorldReference
        {
            public string Kind;
            public string World;
            public string Type;
            public ulong LotId;
        }

        private sealed class WirePersonalPhoneReference
        {
            public ulong Owner;
            public string Type;
        }

        private static string WireTypeId(Type type)
        {
            if (type == null || type.FullName == null) throw new InvalidOperationException("anonymous/open wire type");
            string assembly = type.Assembly.GetName().Name;
            if (!WireClosedTypeAllowed(type, 0)) throw new InvalidOperationException("unsupported assembly/type argument " + assembly + " " + type.FullName);
            return assembly + "|" + type.FullName;
        }

        private static bool WireAssemblyAllowed(string name)
        {
            return name == "mscorlib" || name == "System" || name == "SimIFace" || name == "ScriptCore" ||
                name == "Sims3GameplaySystems" || name == "Sims3GameplayObjects" || name == "Sims3StoreObjects" || name == "Sims3Metadata" || name == "UI" ||
                name == "TS3MultiplayerObservation";
        }

        private static bool WireClosedTypeAllowed(Type type, int depth)
        {
            if (type == null || depth > 16 || type.IsPointer || type.IsByRef || type.ContainsGenericParameters || !WireAssemblyAllowed(type.Assembly.GetName().Name)) return false;
            if (type.HasElementType && !WireClosedTypeAllowed(type.GetElementType(), depth + 1)) return false;
            if (type.IsGenericType)
                foreach (Type argument in type.GetGenericArguments()) if (!WireClosedTypeAllowed(argument, depth + 1)) return false;
            return true;
        }

        private static Type WireResolveType(string name)
        {
            if (name == null || name.Length > 4096) throw new InvalidOperationException("invalid wire type identifier");
            int split = name.IndexOf('|');
            if (split <= 0 || !WireAssemblyAllowed(name.Substring(0, split))) throw new InvalidOperationException("wire assembly is not allowed");
            Type type = Type.GetType(name.Substring(split + 1) + ", " + name.Substring(0, split), false);
            if (type == null || WireTypeId(type) != name || type.ContainsGenericParameters || type.IsPointer || type.IsByRef)
                throw new InvalidOperationException("wire type cannot be resolved: " + name);
            return type;
        }

        private static List<FieldInfo> WireGetFields(Type type, bool interactionFields)
        {
            List<FieldInfo> fields = new List<FieldInfo>();
            int levels = 0;
            for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
            {
                if (++levels > 64) throw new InvalidOperationException("wire type hierarchy exceeds limit");
                if (interactionFields && WireIsInteractionInfrastructure(current)) break;
                foreach (FieldInfo field in current.GetFields(WireFields))
                    if (!field.IsStatic && (!interactionFields || WireInstanceDataField(field))) fields.Add(field);
            }
            if (fields.Count > 256) throw new InvalidOperationException("wire object has too many fields: " + type.FullName);
            fields.Sort(delegate(FieldInfo a, FieldInfo b) {
                int order = String.CompareOrdinal(WireTypeId(a.DeclaringType), WireTypeId(b.DeclaringType));
                return order != 0 ? order : String.CompareOrdinal(a.Name, b.Name);
            });
            return fields;
        }

        private static bool WireIsInteractionInfrastructure(Type type)
        {
            if (type == typeof(InteractionInstance)) return true;
            string name = type.FullName;
            return name != null && (name.StartsWith("Sims3.Gameplay.Interactions.InteractionInstance`") ||
                name.StartsWith("Sims3.Gameplay.Interactions.Interaction`") || name.StartsWith("Sims3.Gameplay.Interactions.InteractionGameObjectHit`"));
        }

        // CreateInstanceFromParameters/ConfigureInteraction own execution objects.
        // Copying them overwrites local callbacks, stage owners and native handles.
        // This selection is based on declared types, so capture and apply use the
        // same schema even when a field has not been populated on one peer yet.
        private static bool WireInstanceDataField(FieldInfo field)
        {
            // Manual walk is parameterless. Its fields belong to each local execution.
            if (field.DeclaringType == typeof(ManualWalk)) return false;
            // These are runtime handsets created by PlaceCall/Answer, not the
            // selected phone. Their IDs are private to one execution.
            string owner = field.DeclaringType.FullName;
            if (field.Name == "mHandset" && (owner == "Sims3.Gameplay.Objects.Electronics.Phone+Call" ||
                owner == "Sims3.Gameplay.Objects.Electronics.Phone+Answer" || owner == "Sims3.Gameplay.Objects.Electronics.Phone+CallIntelligenceAgency")) return false;
            return !typeof(InteractionDefinition).IsAssignableFrom(field.FieldType) &&
                !WireFactoryStateType(field.FieldType, 0);
        }

        private static bool WireFactoryStateType(Type type, int depth)
        {
            if (depth > 16) throw new InvalidOperationException("factory state type exceeds limit");
            if (typeof(Stage).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type) ||
                typeof(InteractionInstance).IsAssignableFrom(type) || typeof(Route).IsAssignableFrom(type) ||
                typeof(StateMachineClient).IsAssignableFrom(type) || typeof(VisualEffect).IsAssignableFrom(type) ||
                typeof(Sim.SwitchOutfitHelper).IsAssignableFrom(type) || typeof(ObjectSound).IsAssignableFrom(type) ||
                typeof(Sims3.Gameplay.ActorSystems.Posture).IsAssignableFrom(type) || typeof(Sims3.Gameplay.EventSystem.EventListener).IsAssignableFrom(type) ||
                typeof(Conversation).IsAssignableFrom(type) || typeof(ReactionBroadcaster).IsAssignableFrom(type) ||
                typeof(DynamicRegionBase).IsAssignableFrom(type) || typeof(AlarmManager).IsAssignableFrom(type) ||
                typeof(Situation).IsAssignableFrom(type) || typeof(Sims3.Gameplay.ObjectComponents.RoutingComponent).IsAssignableFrom(type) ||
                typeof(IScriptProxy).IsAssignableFrom(type) || type == typeof(AlarmHandle)) return true;
            // Only known containers are inspected. In particular List<object>
            // remains data: picker choices must never disappear by heuristics.
            if (type.IsArray) return WireFactoryStateType(type.GetElementType(), depth + 1);
            if (type.IsGenericType)
            {
                Type generic = type.GetGenericTypeDefinition();
                if (generic == typeof(List<>) || generic == typeof(Dictionary<,>) || generic == typeof(Nullable<>))
                    foreach (Type argument in type.GetGenericArguments())
                        if (WireFactoryStateType(argument, depth + 1)) return true;
            }
            return false;
        }

        private static void WireValidateDefinitionAliases(InteractionInstance instance)
        {
            for (Type current = instance.GetType(); current != null && current != typeof(object); current = current.BaseType)
            {
                if (WireIsInteractionInfrastructure(current)) break;
                foreach (FieldInfo field in current.GetFields(WireFields))
                {
                    if (field.IsStatic || !typeof(InteractionDefinition).IsAssignableFrom(field.FieldType)) continue;
                    object value = field.GetValue(instance);
                    if (value != null && !Object.ReferenceEquals(value, instance.InteractionDefinition))
                        throw new InvalidOperationException("instance contains a distinct definition choice " + current.FullName + "." + field.Name);
                }
            }
        }

        private static bool WirePassiveType(Type type)
        {
            if (type == null || type.IsAbstract || type.IsInterface || type.ContainsGenericParameters || type.IsPointer || type.IsByRef) return false;
            string assembly = type.Assembly.GetName().Name;
            if (!WireAssemblyAllowed(assembly) || assembly == "mscorlib" || assembly == "System" ||
                type.FullName == null || !type.FullName.StartsWith("Sims3.")) return false;
            if (typeof(IGameObject).IsAssignableFrom(type) || typeof(SimDescription).IsAssignableFrom(type) ||
                typeof(InteractionInstance).IsAssignableFrom(type) || typeof(InteractionDefinition).IsAssignableFrom(type) ||
                typeof(Delegate).IsAssignableFrom(type) || typeof(IDisposable).IsAssignableFrom(type) || typeof(IAlarmOwner).IsAssignableFrom(type) || typeof(MemberInfo).IsAssignableFrom(type)) return false;
            string name = type.FullName;
            if (name.IndexOf("StateMachine") >= 0 || name.IndexOf("AlarmManager") >= 0 || name.IndexOf("RoutingComponent") >= 0 ||
                name.IndexOf("ScriptProxy") >= 0 || name.IndexOf("Situation") >= 0 || name.IndexOf("Simulator") >= 0) return false;
            if (!type.IsValueType)
                for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
                    if (current.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) != null) return false;
            return true;
        }

        private static bool WireCanAllocateClass()
        {
            if (sWireAllocationSupport == 0)
            {
                try
                {
                    object probe = FormatterServices.GetUninitializedObject(typeof(WireAllocationProbe));
                    FieldInfo field = typeof(WireAllocationProbe).GetField("Value");
                    field.SetValue(probe, 123);
                    sWireAllocationSupport = (int)field.GetValue(probe) == 123 ? 1 : -1;
                }
                catch (Exception ex) { sWireAllocationSupport = -1; Log("wire class allocation unavailable " + ex.GetType().Name + " " + ex.Message); }
            }
            return sWireAllocationSupport > 0;
        }

        private static bool WireListType(Type type)
        {
            return type == typeof(ArrayList) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>));
        }

        private static bool WireDictionaryType(Type type)
        {
            return type == typeof(Hashtable) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>));
        }

        private static bool WireWriteReference(WireWriter writer, object value, out int id)
        {
            for (int index = 0; index < writer.Seen.Count; index++)
                if (Object.ReferenceEquals(value, writer.Seen[index]))
                { id = index + 1; writer.Token("ref"); writer.Count(id); return true; }
            if (writer.Seen.Count >= WireNodeLimit) throw new InvalidOperationException("wire reference count exceeds limit");
            writer.Seen.Add(value); id = writer.Seen.Count; return false;
        }

        private static void WireRegisterReference(WireReader reader, int id, object value)
        {
            if (id <= 0 || id != reader.Objects.Count + 1 || reader.Objects.Count >= WireNodeLimit)
                throw new InvalidOperationException("invalid/duplicate wire graph identity");
            reader.Objects.Add(id, value);
        }

        private static string WireEncodeString(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (Char.IsHighSurrogate(value[i]))
                {
                    if (++i >= value.Length || !Char.IsLowSurrogate(value[i])) throw new InvalidOperationException("string contains an unmatched surrogate");
                }
                else if (Char.IsLowSurrogate(value[i])) throw new InvalidOperationException("string contains an unmatched surrogate");
            }
            return WireBase64Encode(Encoding.UTF8.GetBytes(value));
        }

        private const string WireBase64Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

        private static string WireBase64Encode(byte[] bytes)
        {
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < bytes.Length; i += 3)
            {
                uint value = (uint)bytes[i] << 16;
                if (i + 1 < bytes.Length) value |= (uint)bytes[i + 1] << 8;
                if (i + 2 < bytes.Length) value |= bytes[i + 2];
                text.Append(WireBase64Alphabet[(int)(value >> 18) & 63]); text.Append(WireBase64Alphabet[(int)(value >> 12) & 63]);
                text.Append(i + 1 < bytes.Length ? WireBase64Alphabet[(int)(value >> 6) & 63] : '=');
                text.Append(i + 2 < bytes.Length ? WireBase64Alphabet[(int)value & 63] : '=');
            }
            return text.ToString();
        }

        private static byte[] WireBase64Decode(string text)
        {
            if (text.Length % 4 != 0 || text.Length > WireLimit) throw new InvalidOperationException("invalid base64 wire string length");
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < text.Length; i += 4)
            {
                uint value = 0; int padding = 0;
                for (int j = 0; j < 4; j++)
                {
                    char c = text[i + j]; value <<= 6;
                    if (c == '=')
                    {
                        if (j < 2 || i + 4 != text.Length) throw new InvalidOperationException("invalid base64 padding");
                        padding++;
                    }
                    else
                    {
                        int digit = WireBase64Alphabet.IndexOf(c);
                        if (digit < 0 || padding != 0) throw new InvalidOperationException("invalid base64 wire character");
                        value |= (uint)digit;
                    }
                }
                bytes.Add((byte)(value >> 16));
                if (padding < 2) bytes.Add((byte)(value >> 8));
                if (padding == 0) bytes.Add((byte)value);
            }
            byte[] result = bytes.ToArray();
            if (WireBase64Encode(result) != text) throw new InvalidOperationException("non-canonical base64 wire string");
            return result;
        }

        private static ulong WireObjectGuid(ulong value)
        {
            if (value == 0 || value == UInt64.MaxValue) return value;
            IGameObject gameObject = FindNetworkObject(value);
            return gameObject != null ? NetworkObjectId(gameObject) : value;
        }

        private static string WireWorldKey(WorldName world, string file)
        {
            if (String.IsNullOrEmpty(file)) throw new InvalidOperationException("world filename is unavailable");
            int separator = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
            string name = file.Substring(separator + 1);
            if (name.Length == 0) throw new InvalidOperationException("world filename is empty");
            return ((ulong)world).ToString(CultureInfo.InvariantCulture) + ":" + name.ToLowerInvariant();
        }

        private static string WireCurrentWorldKey()
        {
            return WireWorldKey(GameUtils.GetCurrentWorld(), World.GetWorldFileName());
        }

        private static WireWorldReference WireCaptureWorldReference(IGameObject value, string world)
        {
            Lot lot = value as Lot;
            if (lot != null)
            {
                if (!lot.IsWorldLot && lot.LotId == 0) throw new InvalidOperationException("lot has no persistent identity");
                return new WireWorldReference { Kind = lot.IsWorldLot ? "worldlot" : "lot", World = world, Type = WireTypeId(value.GetType()), LotId = lot.LotId };
            }
            if (value is Terrain)
                return new WireWorldReference { Kind = "terrain", World = world, Type = WireTypeId(value.GetType()) };
            throw new InvalidOperationException("object is not a world reference");
        }

        private static void WireWriteWorldReference(WireWriter writer, WireWorldReference value)
        {
            writer.Token(value.Kind); writer.Token(WireEncodeString(value.World)); writer.Token(value.Type);
            if (value.Kind != "terrain") writer.Token(value.LotId.ToString(CultureInfo.InvariantCulture));
        }

        private static WireWorldReference WireReadWorldReference(WireReader reader, string kind)
        {
            string encoded = reader.Token(); byte[] bytes = WireBase64Decode(encoded);
            string world = Encoding.UTF8.GetString(bytes, 0, bytes.Length);
            if (WireEncodeString(world) != encoded) throw new InvalidOperationException("invalid world reference UTF8");
            return new WireWorldReference { Kind = kind, World = world, Type = reader.Token(),
                LotId = kind == "terrain" ? 0 : UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture) };
        }

        private static void WireValidateWorldReference(WireWorldReference reference, string world, IGameObject value)
        {
            if (reference.Kind != "lot" && reference.Kind != "worldlot" && reference.Kind != "terrain")
                throw new InvalidOperationException("unknown world reference kind");
            if (reference.World != world) throw new InvalidOperationException("world reference belongs to a different world");
            if (value == null) throw new InvalidOperationException("world reference not found kind=" + reference.Kind + " lot=" + reference.LotId);
            if (WireTypeId(value.GetType()) != reference.Type) throw new InvalidOperationException("world reference type differs from local world");
            if (reference.Kind == "terrain")
            {
                if (!(value is Terrain)) throw new InvalidOperationException("terrain reference did not resolve to Terrain");
                return;
            }
            Lot lot = value as Lot;
            if (lot == null || lot.LotId != reference.LotId || lot.IsWorldLot != (reference.Kind == "worldlot"))
                throw new InvalidOperationException("lot reference identity differs from local world");
        }

        private static IPhoneCell WireMatchPersonalPhone(IPhoneCell match, IPhoneCell candidate, string type, bool owned)
        {
            if (candidate == null || !owned || WireTypeId(candidate.GetType()) != type) return match;
            if (match != null && !Object.ReferenceEquals(match, candidate))
                throw new InvalidOperationException("personal phone identity is ambiguous for owner/type");
            return candidate;
        }

        private static IPhoneCell WireFindPersonalPhone(Sim owner, string type)
        {
            if (owner == null || owner.Inventory == null) throw new InvalidOperationException("personal phone owner is unavailable");
            IPhoneCell match = null;
            foreach (IPhoneCell phone in owner.Inventory.FindAll<IPhoneCell>(false))
                match = WireMatchPersonalPhone(match, phone, type, phone != null && Object.ReferenceEquals(phone.Owner, owner));
            if (match == null) throw new InvalidOperationException("personal phone not found for owner/type " + type);
            return match;
        }

        private static WirePersonalPhoneReference WireCapturePersonalPhone(IPhoneCell phone)
        {
            Sim owner = phone.Owner as Sim;
            if (owner == null || owner.SimDescription == null) throw new InvalidOperationException("personal phone has no Sim owner");
            ulong id = NetworkSimId(owner.SimDescription);
            if (PlayerModeEnabled && (id <= PlayerNetworkBase || id > PlayerNetworkBase + 8))
                throw new InvalidOperationException("personal phone owner is not a registered multiplayer Sim");
            string type = WireTypeId(phone.GetType());
            if (!Object.ReferenceEquals(WireFindPersonalPhone(owner, type), phone))
                throw new InvalidOperationException("personal phone is not the owner's unique inventory phone");
            return new WirePersonalPhoneReference { Owner = id, Type = type };
        }

        private static void WireWritePersonalPhone(WireWriter writer, WirePersonalPhoneReference phone)
        {
            writer.Token("personalphone"); writer.Token(phone.Owner.ToString(CultureInfo.InvariantCulture)); writer.Token(phone.Type);
        }

        private static WirePersonalPhoneReference WireReadPersonalPhone(WireReader reader)
        {
            return new WirePersonalPhoneReference { Owner = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture), Type = reader.Token() };
        }

        private static ulong WireLocalGuid(ulong value)
        {
            if (value > PlayerNetworkBase && value <= PlayerNetworkBase + 8)
            {
                IGameObject gameObject = FindNetworkObject(value);
                if (gameObject == null) throw new InvalidOperationException("logical object is not present: " + value);
                return gameObject.ObjectId.Value;
            }
            return value;
        }

        private static unsafe void WireWriteValue(WireWriter writer, object value, int depth)
        {
            if (depth > 12 || ++writer.Nodes > WireNodeLimit) throw new InvalidOperationException("wire graph exceeds depth/node limit");
            if (value == null) { writer.Token("null"); return; }
            Type type = value.GetType();
            if (value is Lot || value is Terrain)
            { WireWriteWorldReference(writer, WireCaptureWorldReference((IGameObject)value, WireCurrentWorldKey())); return; }
            CarOwnable driveCar = value as CarOwnable;
            if (driveCar != null && sDriveCars.ContainsValue(driveCar))
            {
                writer.Token("game"); writer.Token(NetworkObjectId(driveCar).ToString(CultureInfo.InvariantCulture));
                writer.Token(WireTypeId(type)); return;
            }
            IGameObject inventoryObject = value as IGameObject;
            ulong inventoryOwner, inventoryToken;
            if (inventoryObject != null && TryGetNetworkInventoryIdentity(inventoryObject, out inventoryOwner, out inventoryToken))
            {
                writer.Token("inventory"); writer.Token(inventoryOwner.ToString(CultureInfo.InvariantCulture));
                writer.Token(inventoryToken.ToString(CultureInfo.InvariantCulture)); writer.Token(WireTypeId(type)); return;
            }
            if (value is IPhoneCell) { WireWritePersonalPhone(writer, WireCapturePersonalPhone((IPhoneCell)value)); return; }
            if (value is IGameObject) { writer.Token("game"); writer.Token(NetworkObjectId((IGameObject)value).ToString(CultureInfo.InvariantCulture)); writer.Token(WireTypeId(type)); return; }
            if (value is SimDescription) { writer.Token("sim"); writer.Token(NetworkSimId((SimDescription)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is Relationship)
            {
                Relationship relationship = (Relationship)value; writer.Token("relationship");
                WireWriteValue(writer, relationship.SimDescriptionA, depth + 1); WireWriteValue(writer, relationship.SimDescriptionB, depth + 1); return;
            }
            if (value is Household)
            {
                foreach (KeyValuePair<int, Household> pair in sPlayerHouseholds)
                    if (pair.Value == value) { writer.Token("household"); writer.Count(pair.Key); return; }
                throw new InvalidOperationException("only a registered player household can be referenced");
            }
            if (value is ObjectGuid)
            {
                ulong id = ((ObjectGuid)value).Value;
                IGameObject referenced = id == 0 || id == UInt64.MaxValue ? null : FindNetworkObject(id);
                if (referenced != null) { writer.Token("guidref"); WireWriteValue(writer, referenced, depth + 1); }
                else { writer.Token("guid"); writer.Token(WireObjectGuid(id).ToString(CultureInfo.InvariantCulture)); }
                return;
            }
            if (type.IsEnum)
            {
                writer.Token("enum"); writer.Token(WireTypeId(type));
                WireWriteValue(writer, Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture), depth + 1); return;
            }
            if (value is string) { writer.Token("str"); writer.Token(WireEncodeString((string)value)); return; }
            if (value is bool) { writer.Token("bool"); writer.Token((bool)value ? "1" : "0"); return; }
            if (value is char) { writer.Token("char"); writer.Token(((ushort)(char)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is float) { float number = (float)value; writer.Token("f32"); writer.Token((*(uint*)&number).ToString("X8", CultureInfo.InvariantCulture)); return; }
            if (value is double) { double number = (double)value; writer.Token("f64"); writer.Token((*(ulong*)&number).ToString("X16", CultureInfo.InvariantCulture)); return; }
            if (value is decimal) { writer.Token("dec"); writer.Token(((decimal)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is byte || value is sbyte || value is short || value is ushort || value is int || value is uint || value is long || value is ulong)
            { writer.Token("int"); writer.Token(WireTypeId(type)); writer.Token(Convert.ToString(value, CultureInfo.InvariantCulture)); return; }
            if (value is Vector2) { Vector2 v = (Vector2)value; writer.Token("v2"); WireWriteValue(writer, v.x, depth + 1); WireWriteValue(writer, v.y, depth + 1); return; }
            if (value is Vector3) { Vector3 v = (Vector3)value; writer.Token("v3"); WireWriteValue(writer, v.x, depth + 1); WireWriteValue(writer, v.y, depth + 1); WireWriteValue(writer, v.z, depth + 1); return; }
            if (value is ResourceKey) { ResourceKey v = (ResourceKey)value; writer.Token("res"); WireWriteValue(writer, v.TypeId, depth + 1); WireWriteValue(writer, v.GroupId, depth + 1); WireWriteValue(writer, v.InstanceId, depth + 1); return; }
            if (value is GameObjectHit)
            {
                GameObjectHit hit = (GameObjectHit)value; writer.Token("hit");
                WireWriteValue(writer, hit.mType, depth + 1); WireWriteValue(writer, new ObjectGuid(hit.mId), depth + 1);
                WireWriteValue(writer, hit.mLayerMask, depth + 1); WireWriteValue(writer, hit.mPoint, depth + 1); return;
            }
            if (type.IsArray)
            {
                Array array = (Array)value;
                if (array.Rank != 1 || array.GetLowerBound(0) != 0) throw new InvalidOperationException("only zero-based one-dimensional arrays are supported");
                if (array.Length > WireCollectionLimit) throw new InvalidOperationException("array exceeds wire item limit");
                int id; if (WireWriteReference(writer, value, out id)) return;
                writer.Token("array"); writer.Count(id); writer.Token(WireTypeId(type.GetElementType())); writer.Count(array.Length);
                foreach (object element in array) WireWriteValue(writer, element, depth + 1); return;
            }
            if (WireListType(type))
            {
                IList list = (IList)value;
                if (list.Count > WireCollectionLimit) throw new InvalidOperationException("list exceeds wire item limit");
                int id; if (WireWriteReference(writer, value, out id)) return;
                writer.Token("list"); writer.Count(id); writer.Token(WireTypeId(type)); writer.Count(list.Count);
                foreach (object element in list) WireWriteValue(writer, element, depth + 1); return;
            }
            if (WireDictionaryType(type))
            {
                IDictionary dictionary = (IDictionary)value;
                if (dictionary.Count > WireCollectionLimit) throw new InvalidOperationException("dictionary exceeds wire item limit");
                int id; if (WireWriteReference(writer, value, out id)) return;
                writer.Token("dict"); writer.Count(id); writer.Token(WireTypeId(type)); writer.Count(dictionary.Count);
                // Stable ordering is necessary for definition fingerprints.
                List<KeyValuePair<string, DictionaryEntry>> entries = new List<KeyValuePair<string, DictionaryEntry>>();
                foreach (DictionaryEntry entry in dictionary)
                { WireWriter key = new WireWriter(); WireWriteValue(key, entry.Key, depth + 1); entries.Add(new KeyValuePair<string, DictionaryEntry>(key.Text.ToString(), entry)); }
                entries.Sort(delegate(KeyValuePair<string, DictionaryEntry> a, KeyValuePair<string, DictionaryEntry> b) { return String.CompareOrdinal(a.Key, b.Key); });
                foreach (KeyValuePair<string, DictionaryEntry> entry in entries)
                { WireWriteValue(writer, entry.Value.Key, depth + 1); WireWriteValue(writer, entry.Value.Value, depth + 1); }
                return;
            }
            if (!WirePassiveType(type)) throw new InvalidOperationException("unsupported parameter type " + type.FullName);
            int recordId = 0;
            if (!type.IsValueType)
            {
                if (!WireCanAllocateClass()) throw new InvalidOperationException("runtime cannot restore passive class " + type.FullName);
                if (WireWriteReference(writer, value, out recordId)) return;
            }
            writer.Token("record"); writer.Count(recordId); writer.Token(WireTypeId(type)); WireWriteFields(writer, value, WireGetFields(type, false), depth + 1);
        }

        private static void WireWriteFields(WireWriter writer, object instance, List<FieldInfo> fields, int depth)
        {
            writer.Count(fields.Count);
            foreach (FieldInfo field in fields)
            {
                writer.Token(WireTypeId(field.DeclaringType)); writer.Token(field.Name);
                try { WireWriteValue(writer, field.GetValue(instance), depth); }
                catch (Exception ex) { throw new InvalidOperationException(field.DeclaringType.FullName + "." + field.Name + ": " + ex.Message); }
            }
        }

        private static bool WireIntegralType(Type type)
        {
            return type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
                type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);
        }

        private static T WireExpect<T>(object value)
        {
            if (!(value is T)) throw new InvalidOperationException("wire value is not " + typeof(T).FullName);
            return (T)value;
        }

        private static unsafe object WireReadValue(WireReader reader, int depth)
        {
            if (depth > 12 || ++reader.Nodes > WireNodeLimit) throw new InvalidOperationException("wire graph exceeds depth/node limit");
            string tag = reader.Token();
            if (tag == "null") return null;
            if (tag == "ref")
            {
                int id = reader.Count(WireNodeLimit); object value;
                if (!reader.Objects.TryGetValue(id, out value)) throw new InvalidOperationException("unresolved wire graph reference");
                return value;
            }
            if (tag == "lot" || tag == "worldlot" || tag == "terrain")
            {
                WireWorldReference reference = WireReadWorldReference(reader, tag);
                string world = WireCurrentWorldKey();
                if (reference.World != world) throw new InvalidOperationException("world reference belongs to a different world");
                IGameObject game = tag == "terrain" ? (IGameObject)Terrain.Singleton :
                    (tag == "worldlot" ? LotManager.GetWorldLot() : LotManager.GetLot(reference.LotId));
                WireValidateWorldReference(reference, world, game); return game;
            }
            if (tag == "game")
            {
                ulong id = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture); string expectedType = reader.Token();
                IGameObject game = FindNetworkObject(id);
                if (game == null) throw new InvalidOperationException("game object not found " + id + " type=" + expectedType);
                if (WireTypeId(game.GetType()) != expectedType) throw new InvalidOperationException("game object identity/type mismatch " + id);
                return game;
            }
            if (tag == "inventory")
            {
                ulong owner = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture), token = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture);
                string expectedType = reader.Token();
                if (owner <= PlayerNetworkBase || owner > PlayerNetworkBase + 8 || token == 0 || token == UInt64.MaxValue)
                    throw new InvalidOperationException("invalid inventory object identity");
                IGameObject item = FindNetworkInventoryObject(owner, token, expectedType);
                if (item == null) throw new InvalidOperationException("inventory object not found origin=" + owner + " token=" + token + " type=" + expectedType);
                return item;
            }
            if (tag == "personalphone")
            {
                WirePersonalPhoneReference phone = WireReadPersonalPhone(reader);
                if (PlayerModeEnabled && (phone.Owner <= PlayerNetworkBase || phone.Owner > PlayerNetworkBase + 8))
                    throw new InvalidOperationException("personal phone reference does not name a multiplayer Sim");
                SimDescription owner = FindNetworkSim(phone.Owner);
                if (owner == null || owner.CreatedSim == null) throw new InvalidOperationException("personal phone owner is not instantiated");
                return WireFindPersonalPhone(owner.CreatedSim, phone.Type);
            }
            if (tag == "sim") { ulong id = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture); SimDescription sim = FindNetworkSim(id); if (sim == null) throw new InvalidOperationException("SimDescription not found " + id); return sim; }
            if (tag == "relationship")
            {
                SimDescription a = WireExpect<SimDescription>(WireReadValue(reader, depth + 1)), b = WireExpect<SimDescription>(WireReadValue(reader, depth + 1));
                if (a == b) throw new InvalidOperationException("relationship requires different Sims");
                return Relationship.Get(a, b, true);
            }
            if (tag == "household")
            {
                int slot = reader.Count(8); Household household;
                if (!sPlayerHouseholds.TryGetValue(slot, out household)) throw new InvalidOperationException("player household is not present");
                return household;
            }
            if (tag == "guid") return new ObjectGuid(WireLocalGuid(UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture)));
            if (tag == "guidref") return WireExpect<IGameObject>(WireReadValue(reader, depth + 1)).ObjectId;
            if (tag == "enum") { Type type = WireResolveType(reader.Token()); object number = WireReadValue(reader, depth + 1); if (!type.IsEnum || number == null || number.GetType() != Enum.GetUnderlyingType(type)) throw new InvalidOperationException("invalid wire enum underlying type"); return Enum.ToObject(type, number); }
            if (tag == "str")
            {
                string encoded = reader.Token(); byte[] bytes = WireBase64Decode(encoded);
                string decoded = Encoding.UTF8.GetString(bytes, 0, bytes.Length);
                if (WireEncodeString(decoded) != encoded) throw new InvalidOperationException("non-canonical/invalid UTF8 wire string");
                return decoded;
            }
            if (tag == "bool") { string value = reader.Token(); if (value != "0" && value != "1") throw new InvalidOperationException("invalid wire boolean"); return value == "1"; }
            if (tag == "char") return (char)UInt16.Parse(reader.Token(), CultureInfo.InvariantCulture);
            if (tag == "f32") { uint bits = UInt32.Parse(reader.Token(), NumberStyles.HexNumber, CultureInfo.InvariantCulture); return *(float*)&bits; }
            if (tag == "f64") { ulong bits = UInt64.Parse(reader.Token(), NumberStyles.HexNumber, CultureInfo.InvariantCulture); return *(double*)&bits; }
            if (tag == "dec") return Decimal.Parse(reader.Token(), CultureInfo.InvariantCulture);
            if (tag == "int") { Type type = WireResolveType(reader.Token()); if (!WireIntegralType(type)) throw new InvalidOperationException("invalid integral wire type"); return Convert.ChangeType(reader.Token(), type, CultureInfo.InvariantCulture); }
            if (tag == "v2") return new Vector2(WireExpect<float>(WireReadValue(reader, depth + 1)), WireExpect<float>(WireReadValue(reader, depth + 1)));
            if (tag == "v3") return new Vector3(WireExpect<float>(WireReadValue(reader, depth + 1)), WireExpect<float>(WireReadValue(reader, depth + 1)), WireExpect<float>(WireReadValue(reader, depth + 1)));
            if (tag == "res") { uint type = WireExpect<uint>(WireReadValue(reader, depth + 1)), group = WireExpect<uint>(WireReadValue(reader, depth + 1)); ulong instance = WireExpect<ulong>(WireReadValue(reader, depth + 1)); return new ResourceKey(instance, type, group); }
            if (tag == "hit")
            {
                GameObjectHit hit = new GameObjectHit(); hit.mType = WireExpect<GameObjectHitType>(WireReadValue(reader, depth + 1));
                hit.mId = WireExpect<ObjectGuid>(WireReadValue(reader, depth + 1)).Value; hit.mLayerMask = WireExpect<uint>(WireReadValue(reader, depth + 1));
                hit.mPoint = WireExpect<Vector3>(WireReadValue(reader, depth + 1)); return hit;
            }
            if (tag == "array")
            {
                int id = reader.Count(WireNodeLimit); Type element = WireResolveType(reader.Token()); int count = reader.Count(WireCollectionLimit);
                Array array = Array.CreateInstance(element, count);
                WireRegisterReference(reader, id, array);
                for (int i = 0; i < count; i++) array.SetValue(WireReadValue(reader, depth + 1), i);
                return array;
            }
            if (tag == "list")
            {
                int id = reader.Count(WireNodeLimit); Type type = WireResolveType(reader.Token()); if (!WireListType(type)) throw new InvalidOperationException("unsupported wire list type");
                IList list = (IList)Activator.CreateInstance(type); int count = reader.Count(WireCollectionLimit);
                WireRegisterReference(reader, id, list);
                for (int i = 0; i < count; i++) list.Add(WireReadValue(reader, depth + 1)); return list;
            }
            if (tag == "dict")
            {
                int id = reader.Count(WireNodeLimit); Type type = WireResolveType(reader.Token()); if (!WireDictionaryType(type)) throw new InvalidOperationException("unsupported wire dictionary type");
                IDictionary dictionary = (IDictionary)Activator.CreateInstance(type); int count = reader.Count(WireCollectionLimit);
                WireRegisterReference(reader, id, dictionary);
                for (int i = 0; i < count; i++) { object key = WireReadValue(reader, depth + 1); object value = WireReadValue(reader, depth + 1); dictionary.Add(key, value); }
                return dictionary;
            }
            if (tag == "record")
            {
                int id = reader.Count(WireNodeLimit); Type type = WireResolveType(reader.Token()); if (!WirePassiveType(type)) throw new InvalidOperationException("wire record type is not passive " + type.FullName);
                if (!type.IsValueType && !WireCanAllocateClass()) throw new InvalidOperationException("runtime cannot restore passive record " + type.FullName);
                if (type.IsValueType ? id != 0 : id == 0) throw new InvalidOperationException("wire record graph identity/type mismatch");
                object record = type.IsValueType ? Activator.CreateInstance(type) : FormatterServices.GetUninitializedObject(type);
                if (!type.IsValueType) WireRegisterReference(reader, id, record);
                WireSetFields(record, WireGetFields(type, false), WireReadFields(reader, depth + 1)); return record;
            }
            throw new InvalidOperationException("unsupported wire tag " + tag);
        }

        private static List<WireFieldValue> WireReadFields(WireReader reader, int depth)
        {
            int count = reader.Count(256); List<WireFieldValue> values = new List<WireFieldValue>();
            for (int i = 0; i < count; i++)
            {
                string owner = reader.Token(), name = reader.Token();
                if (owner.Length > 4096 || name.Length > 512) throw new InvalidOperationException("wire field identifier exceeds limit");
                values.Add(new WireFieldValue { Owner = owner, Name = name, Value = WireReadValue(reader, depth) });
            }
            return values;
        }

        private static void WireSetFields(object instance, List<FieldInfo> fields, List<WireFieldValue> values)
        {
            if (fields.Count != values.Count) throw new InvalidOperationException("wire field schema differs from local game");
            for (int i = 0; i < fields.Count; i++)
            {
                FieldInfo field = fields[i]; WireFieldValue value = values[i];
                if (WireTypeId(field.DeclaringType) != value.Owner || field.Name != value.Name) throw new InvalidOperationException("wire field schema/order mismatch");
                Type nullable = Nullable.GetUnderlyingType(field.FieldType);
                if (value.Value == null ? (field.FieldType.IsValueType && nullable == null) :
                    !(nullable == null ? field.FieldType : nullable).IsInstanceOfType(value.Value))
                    throw new InvalidOperationException("wire field value type mismatch " + value.Owner + "." + value.Name);
                field.SetValue(instance, value.Value);
            }
        }

        private static string WireDefinitionFingerprint(InteractionDefinition definition)
        {
            WireWriter writer = new WireWriter(); writer.Token(WireTypeId(definition.GetType()));
            WireWriteFields(writer, definition, WireGetFields(definition.GetType(), false), 1);
            return writer.Text.ToString();
        }

        private static InteractionDefinition WireRestoreDefinition(string expectedType, string fingerprint)
        {
            WireReader reader = new WireReader(fingerprint);
            string typeId = reader.Token();
            if (typeId != expectedType) throw new InvalidOperationException("definition fingerprint/type mismatch");
            Type type = WireResolveType(typeId);
            if (type == LiveBuy.Singleton.GetType()) return LiveBuy.RestoreDefinition(fingerprint);
            if (type == ManualWalk.Singleton.GetType())
            {
                if (WireDefinitionFingerprint(ManualWalk.Singleton) != fingerprint)
                    throw new InvalidOperationException("manual walk definition differs between clients");
                return ManualWalk.Singleton;
            }
            // Our built-in command has a fixed singleton on every client.
            // Reuse it rather than allocating an uninitialized custom definition.
            if (type == ManualDrive.Singleton.GetType())
            {
                if (WireDefinitionFingerprint(ManualDrive.Singleton) != fingerprint)
                    throw new InvalidOperationException("manual drive definition differs between clients");
                return ManualDrive.Singleton;
            }
            if (type == RideAlong.Singleton.GetType())
            {
                if (WireDefinitionFingerprint(RideAlong.Singleton) != fingerprint)
                    throw new InvalidOperationException("ride along definition differs between clients");
                return RideAlong.Singleton;
            }
            if (type == LeaveRide.Singleton.GetType())
            {
                if (WireDefinitionFingerprint(LeaveRide.Singleton) != fingerprint)
                    throw new InvalidOperationException("leave ride definition differs between clients");
                return LeaveRide.Singleton;
            }
            if (type == ManualDriveCar.Singleton.GetType())
            {
                if (WireDefinitionFingerprint(ManualDriveCar.Singleton) != fingerprint)
                    throw new InvalidOperationException("car drive definition differs between clients");
                return ManualDriveCar.Singleton;
            }
            if (type == RideAlongCar.Singleton.GetType())
            {
                if (WireDefinitionFingerprint(RideAlongCar.Singleton) != fingerprint)
                    throw new InvalidOperationException("car ride definition differs between clients");
                return RideAlongCar.Singleton;
            }
            string assembly = type.Assembly.GetName().Name;
            if ((assembly != "Sims3GameplaySystems" && assembly != "Sims3GameplayObjects" && assembly != "Sims3StoreObjects") ||
                !type.IsClass || type.IsAbstract || !typeof(InteractionDefinition).IsAssignableFrom(type) ||
                typeof(IGameObject).IsAssignableFrom(type) || typeof(IDisposable).IsAssignableFrom(type) || typeof(IAlarmOwner).IsAssignableFrom(type))
                throw new InvalidOperationException("definition reconstruction is not allowed for " + type.FullName);
            for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
                if (current.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) != null)
                    throw new InvalidOperationException("definition has a finalizer " + type.FullName);
            List<FieldInfo> fields = WireGetFields(type, false);
            List<WireFieldValue> values = WireReadFields(reader, 1); reader.End();
            if (!WireCanAllocateClass()) throw new InvalidOperationException("runtime cannot restore dynamic definitions");
            // All fields are validated against this installed game's metadata.
            // No constructor, menu picker or downloaded implementation is invoked.
            object instance = FormatterServices.GetUninitializedObject(type);
            WireSetFields(instance, fields, values);
            InteractionDefinition definition = (InteractionDefinition)instance;
            if (WireDefinitionFingerprint(definition) != fingerprint)
                throw new InvalidOperationException("reconstructed definition does not match the captured data");
            return definition;
        }

        private static bool TryCaptureInteraction(InteractionInstance item, out string payload, out string reason)
        {
            payload = null; reason = null;
            try
            {
                if (item == null || item.InteractionDefinition == null || item.Target == null) throw new InvalidOperationException("interaction has no definition or target");
                InteractionInstanceParameters parameters = item.GetInteractionParameters();
                if ((parameters.Flags & InteractionFlags.Continuation) != 0 || item is SocialInteractionB)
                    throw new InvalidOperationException("generated counterpart/continuation inherits its parent command");
                WireValidateDefinitionAliases(item);
                LiveBuy purchase = item as LiveBuy;
                if (purchase != null) purchase.CapturePlacement();
                InteractionDefinition definition = ResolveWireDecisionDefinition(item);
                WireWriter writer = new WireWriter(); writer.Token(WireInteractionVersion);
                writer.Token(WireTypeId(definition.GetType())); writer.Token(WireDefinitionFingerprint(definition));
                writer.Token(WireTypeId(item.GetType()));
                WireWriteValue(writer, item.Target, 0); WireWriteValue(writer, item.GetPriority().Level, 0); WireWriteValue(writer, item.GetPriority().Value, 0);
                WireWriteValue(writer, parameters.AutonomySearchType, 0); WireWriteValue(writer, parameters.Flags, 0);
                WireWriteValue(writer, parameters.Hit, 0); WireWriteValue(writer, item.SelectedObjects, 0);
                WireWriteValue(writer, parameters.WasInventoryStackOfObjectsPicked, 0);
                TerrainInteraction terrain = item as TerrainInteraction;
                WireWriteValue(writer, terrain != null, 0); if (terrain != null) WireWriteValue(writer, terrain.GetTargetPosition(), 0);
                WireWriteFields(writer, item, WireGetFields(item.GetType(), true), 1);
                payload = writer.Text.ToString(); return true;
            }
            catch (Exception ex) { reason = ex.GetType().Name + ": " + ex.Message; return false; }
        }

        // A ride command can be delivered after the server admits the drive,
        // but before this replica has run the driver's interaction. Only this
        // synthetic car target is allowed to wait; other missing targets keep
        // the ordinary reconstruction failure path.
        private static bool WireRideCarTargetUnavailable(string payload)
        {
            WireReader reader = new WireReader(payload);
            if (reader.Token() != WireInteractionVersion) return false;
            reader.Token(); reader.Token();
            if (reader.Token() != WireTypeId(typeof(RideAlongCar))) return false;
            if (reader.Token() != "game") return false;
            ulong id = UInt64.Parse(reader.Token());
            if (id <= PlayerNetworkBase + DriveCarNetworkOffset ||
                id > PlayerNetworkBase + DriveCarNetworkOffset + 8UL) return false;
            CarOwnable car = FindNetworkObject(id) as CarOwnable;
            return car == null || car.Driver == null || car.Driver.SimDescription == null ||
                NetworkSimId(car.Driver.SimDescription) != id - DriveCarNetworkOffset;
        }

        private static bool ApplyInteractionPayload(ulong simId, ulong sourceId, string payload, out string rejection)
        {
            rejection = null;
            try
            {
                string commandKey = simId.ToString(CultureInfo.InvariantCulture) + ":" + sourceId.ToString(CultureInfo.InvariantCulture);
                if (IsWireActionStopped(simId, sourceId))
                { Log("rich command skipped terminal sim=" + simId + " id=" + sourceId); return true; }
                if (sWireRemoteActions.ContainsKey(commandKey)) return true;
                if (sWireRemoteActions.Count >= 65536) throw new InvalidOperationException("rich command history exceeds session limit");
                SimDescription description = FindNetworkSim(simId);
                if (description == null || description.CreatedSim == null || description.CreatedSim.InteractionQueue == null) throw new InvalidOperationException("command actor is not instantiated");
                if (PlayerModeEnabled && IsLocalPlayerSim(description)) throw new InvalidOperationException("remote command cannot own local player");
                Sim actor = description.CreatedSim;
                PreparePlayerPresentationForCommand(actor);
                WireReader reader = new WireReader(payload);
                if (reader.Token() != WireInteractionVersion) throw new InvalidOperationException("unsupported interaction wire version");
                string definitionType = reader.Token(), fingerprint = reader.Token(), interactionType = reader.Token();
                Type expectedInteraction = WireResolveType(interactionType);
                if (!typeof(InteractionInstance).IsAssignableFrom(expectedInteraction) || typeof(SocialInteractionB).IsAssignableFrom(expectedInteraction))
                    throw new InvalidOperationException("interaction type is not an originating player command");
                IGameObject target = WireExpect<IGameObject>(WireReadValue(reader, 0));
                BeginWireSimulation(simId, sourceId, target);
                InteractionPriorityLevel level = WireExpect<InteractionPriorityLevel>(WireReadValue(reader, 0)); float priority = WireExpect<float>(WireReadValue(reader, 0));
                AutonomySearchType search = WireExpect<AutonomySearchType>(WireReadValue(reader, 0)); InteractionFlags flags = WireExpect<InteractionFlags>(WireReadValue(reader, 0));
                if ((flags & InteractionFlags.Continuation) != 0)
                    throw new InvalidOperationException("remote command is a generated continuation");
                GameObjectHit hit = WireExpect<GameObjectHit>(WireReadValue(reader, 0)); object selectedValue = WireReadValue(reader, 0);
                List<object> selected = selectedValue == null ? null : WireExpect<List<object>>(selectedValue);
                bool stack = WireExpect<bool>(WireReadValue(reader, 0)), hasDestination = WireExpect<bool>(WireReadValue(reader, 0));
                Vector3 destination = hasDestination ? WireExpect<Vector3>(WireReadValue(reader, 0)) : Vector3.Zero;
                List<WireFieldValue> instanceFields = WireReadFields(reader, 1); reader.End();
                InteractionObjectPair match = null; int equivalent = 0; string candidateFailure = null;
                foreach (InteractionObjectPair pair in target.GetAllInteractionsForActor(actor))
                {
                    if (pair == null || pair.InteractionDefinition == null || WireTypeId(pair.InteractionDefinition.GetType()) != definitionType) continue;
                    try
                    {
                        if (WireDefinitionFingerprint(pair.InteractionDefinition) != fingerprint) continue;
                        if (match == null) match = pair; equivalent++;
                    }
                    catch (Exception ex) { candidateFailure = ex.Message; }
                }
                bool rebuilt = false;
                if (match == null)
                {
                    InteractionDefinition definition = WireRestoreDefinition(definitionType, fingerprint);
                    match = new InteractionObjectPair(definition, target); rebuilt = true;
                }
                InteractionInstanceParameters parameters = new InteractionInstanceParameters(match, actor, new InteractionPriority(level, priority), search, flags, hit, selected, stack);
                InteractionInstance interaction = match.InteractionDefinition.CreateInstanceFromParameters(ref parameters);
                if (interaction == null || WireTypeId(interaction.GetType()) != interactionType) throw new InvalidOperationException("factory returned a different interaction type");
                WireValidateDefinitionAliases(interaction);
                List<FieldInfo> restoredFields = WireGetFields(interaction.GetType(), true);
                WireSetFields(interaction, restoredFields, instanceFields);
                TerrainInteraction terrain = interaction as TerrainInteraction;
                if (hasDestination)
                {
                    if (terrain == null) throw new InvalidOperationException("terrain destination on non-terrain interaction");
                    // Restore only the coordinates. GoHere.SetDestination(Vector3, bool)
                    // also replaces the destination type restored from the wire
                    // (for example, OnSeaWater for an ocean SwimHere).
                    terrain.SetTargetPosition(destination);
                    if (!Object.Equals(terrain.GetTargetPosition(), destination))
                        throw new InvalidOperationException("replay changed the terrain destination");
                }
                // Check the final reconstruction, after setters have run. A
                // setter may silently overwrite a field restored from the wire.
                for (int index = 0; index < restoredFields.Count; ++index)
                    if (!Object.Equals(restoredFields[index].GetValue(interaction), instanceFields[index].Value))
                        throw new InvalidOperationException("replay changed wire field " + instanceFields[index].Owner + "." + instanceFields[index].Name);
                sRemoteInteractionIds[interaction.Id] = true;
                AttachWireCallbacks(interaction, simId, sourceId);
                if (RejectSessionPhoneInteraction(interaction, actor))
                {
                    NotifyWireLifecycle(simId, sourceId, 3, actor);
                    StopWireGroup(GetWireAction(simId, sourceId), 3);
                    sWireRemoteActions[commandKey] = interaction;
                    return true;
                }
                if (TryQueueNetworkTravelReplay(interaction, simId, sourceId))
                {
                    sWireRemoteActions[commandKey] = interaction;
                    Log("rich command accepted-pending-travel sim=" + simId + " id=" + sourceId + " local=" + interaction.Id + " definition=" + definitionType);
                    return true;
                }
                // Passenger exit belongs to the ride interaction or LeaveRide.
                // GetOut may yield, so replay setup must not call it here or
                // eject an approved passenger when the next command arrives.
                bool wasApplying = sApplyingRemote; bool added;
                try { sApplyingRemote = true; added = actor.InteractionQueue.Add(interaction); }
                finally { sApplyingRemote = wasApplying; }
                if (!added)
                {
                    sRemoteInteractionIds.Remove(interaction.Id);
                    // EA's Add can reject an otherwise reconstructed action when
                    // its Test fails or a must-run group occupies the queue.
                    // Keep the failure fatal, but record enough live state to
                    // distinguish those paths on the next reproduction.
                    string postRejectTest;
                    try { postRejectTest = interaction.Test().ToString(); }
                    catch (Exception testError) { postRejectTest = testError.GetType().Name + ": " + testError.Message; }
                    InteractionInstance running = actor.InteractionQueue.RunningInteraction;
                    InteractionInstance transition = actor.InteractionQueue.TransitionInteraction;
                    InteractionInstance head = null; int queueCount = 0;
                    foreach (InteractionInstance queued in actor.InteractionQueue.InteractionList)
                    { if (queueCount == 0) head = queued; ++queueCount; }
                    throw new InvalidOperationException("actor queue rejected interaction type=" + interaction.GetType().FullName +
                        " testAfterReject=" + postRejectTest + " group=" + interaction.GroupId +
                        " queueCount=" + queueCount +
                        " head=" + (head == null ? "none" : head.GetType().FullName + "/" + head.GroupId) +
                        " running=" + (running == null ? "none" : running.GetType().FullName + "/" + running.GroupId) +
                        " transition=" + (transition == null ? "none" : transition.GetType().FullName + "/" + transition.GroupId) +
                        " posture=" + (actor.Posture == null ? "none" : actor.Posture.GetType().FullName) +
                        " target=" + (target == null ? "none" : target.GetType().FullName));
                }
                sWireRemoteActions[commandKey] = interaction;
                Log("rich command applied sim=" + simId + " id=" + sourceId + " local=" + interaction.Id + " definition=" + definitionType + " equivalentCandidates=" + equivalent + " reconstructed=" + rebuilt + " parameters=" + (selected == null ? 0 : selected.Count));
                return true;
            }
            catch (Exception ex) { rejection = ex.GetType().Name + ": " + ex.Message; Log("rich command rejected sim=" + simId + " id=" + sourceId + " reason=" + rejection); return false; }
        }

        private static ulong WireHash(string text)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < text.Length; i++) { hash ^= text[i]; hash = unchecked(hash * 1099511628211UL); }
            return hash;
        }

        private static object WireRoundTrip(object value)
        {
            WireWriter writer = new WireWriter(); WireWriteValue(writer, value, 0);
            WireReader reader = new WireReader(writer.Text.ToString()); object restored = WireReadValue(reader, 0); reader.End(); return restored;
        }

        private static void WireValidateFactoryFieldPolicy()
        {
            bool swimDestinationType = false;
            Type swimHere = typeof(Terrain.GoHere).Assembly.GetType("Sims3.Gameplay.Pools.SwimHere", true);
            foreach (FieldInfo field in WireGetFields(swimHere, true))
                if (field.DeclaringType == typeof(Terrain.GoHere) && field.Name == "mDestinationType" &&
                    field.FieldType == typeof(Terrain.GoHere.DestinationType)) swimDestinationType = true;
            if (!swimDestinationType) throw new InvalidOperationException("SwimHere destination type omitted");

            if (!WireFactoryStateType(typeof(Sim.SwitchOutfitHelper), 0) || !WireFactoryStateType(typeof(ObjectSound), 0) ||
                !WireFactoryStateType(typeof(List<Sim.SwitchOutfitHelper>), 0) || !WireFactoryStateType(typeof(List<ObjectSound>), 0))
                throw new InvalidOperationException("outfit/sound resources must belong to the local factory");
            bool baitSelected = false, baitInfo = false;
            foreach (FieldInfo field in WireGetFields(typeof(Sims3.Gameplay.Objects.Fishing.FishHere), true))
            {
                if (field.Name == "mIndefiniteStage") throw new InvalidOperationException("FishHere stage must belong to the local factory");
                if (field.Name == "BaitSelected") baitSelected = true;
                if (field.Name == "BaitInfoSelected") baitInfo = true;
            }
            if (!baitSelected || !baitInfo) throw new InvalidOperationException("FishHere bait choices omitted");
            foreach (FieldInfo field in WireGetFields(typeof(Sims3.Gameplay.Abstracts.RabbitHole.AttendClassInRabbitHole), true))
                if (field.Name == "mDef") throw new InvalidOperationException("AttendClass definition alias must belong to the local factory");
            bool skill = false, duration = false, cost = false, callback = false;
            foreach (FieldInfo field in WireGetFields(typeof(Sims3.Gameplay.Abstracts.RabbitHole.AttendClassInRabbitHole.Definition), false))
            {
                if (field.Name == "mSkill") skill = true;
                if (field.Name == "mDuration") duration = true;
                if (field.Name == "mCost") cost = true;
                if (field.Name == "mHandleClassFinishedDelegate") callback = true;
            }
            if (!skill || !duration || !cost || !callback) throw new InvalidOperationException("AttendClass definition choices omitted");
        }

        private static void WireValidateWorldReferenceCodec()
        {
            string world = WireWorldKey((WorldName)1, "C:\\source\\Sunset Valley.world");
            if (world != WireWorldKey((WorldName)1, "D:/peer/SUNSET VALLEY.world"))
                throw new InvalidOperationException("world reference key depends on the local installation path");
            WireWorldReference original = new WireWorldReference { Kind = "lot", World = world,
                Type = WireTypeId(typeof(Lot)), LotId = UInt64.MaxValue - 1 };
            WireWriter writer = new WireWriter(); WireWriteWorldReference(writer, original);
            WireReader reader = new WireReader(writer.Text.ToString());
            WireWorldReference restored = WireReadWorldReference(reader, reader.Token()); reader.End();
            if (restored.Kind != original.Kind || restored.World != original.World || restored.Type != original.Type || restored.LotId != original.LotId)
                throw new InvalidOperationException("world reference round trip changed identity");
            bool rejected = false;
            try { WireValidateWorldReference(restored, world + ".other", null); }
            catch (InvalidOperationException) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("world reference accepted another world");
        }

        private static void WireValidatePersonalPhoneCodec()
        {
            if (!typeof(IPhoneCell).IsAssignableFrom(typeof(Sims3.Gameplay.Objects.Electronics.PhoneCell)) ||
                !typeof(IPhoneCell).IsAssignableFrom(typeof(Sims3.Gameplay.Objects.Electronics.PhoneSmart)))
                throw new InvalidOperationException("personal phone types do not expose the inventory owner contract");
            WirePersonalPhoneReference original = new WirePersonalPhoneReference { Owner = 0x5453335000000001UL,
                Type = WireTypeId(typeof(Sims3.Gameplay.Objects.Electronics.PhoneCell)) };
            WireWriter writer = new WireWriter(); WireWritePersonalPhone(writer, original);
            WireReader reader = new WireReader(writer.Text.ToString());
            if (reader.Token() != "personalphone") throw new InvalidOperationException("personal phone tag changed");
            WirePersonalPhoneReference restored = WireReadPersonalPhone(reader); reader.End();
            if (restored.Owner != original.Owner || restored.Type != original.Type)
                throw new InvalidOperationException("personal phone round trip changed owner/type");
        }

        private static unsafe bool ValidateWireCodec()
        {
            try
            {
                WireValidateFactoryFieldPolicy();
                WireValidateWorldReferenceCodec();
                WireValidatePersonalPhoneCodec();
                object[] scalars = new object[] { Byte.MaxValue, SByte.MinValue, Int16.MinValue, UInt16.MaxValue, Int32.MinValue, UInt32.MaxValue,
                    Int64.MinValue, UInt64.MaxValue, true, '\0', '\uD800', 1.234567890123456789m, "a\u00e7\u00e3o \uD83D\uDE42\0: texto", GameObjectHitType.None };
                foreach (object value in scalars)
                {
                    object restored = WireRoundTrip(value);
                    if (restored.GetType() != value.GetType() || !Object.Equals(value, restored)) throw new InvalidOperationException("scalar round trip failed " + value.GetType().FullName);
                }
                uint floatBits = 0x7fc00081; float single = *(float*)&floatBits; float restoredSingle = WireExpect<float>(WireRoundTrip(single));
                if (*(uint*)&restoredSingle != floatBits) throw new InvalidOperationException("single NaN payload bits changed");
                ulong doubleBits = 0x8000000000000000UL; double number = *(double*)&doubleBits; double restoredDouble = WireExpect<double>(WireRoundTrip(number));
                if (*(ulong*)&restoredDouble != doubleBits) throw new InvalidOperationException("double negative zero bits changed");
                Vector2 vector2 = WireExpect<Vector2>(WireRoundTrip(new Vector2(1.25f, -2.5f)));
                Vector3 vector3 = WireExpect<Vector3>(WireRoundTrip(new Vector3(1.25f, -2.5f, 3.75f)));
                if (vector2.x != 1.25f || vector2.y != -2.5f || vector3.x != 1.25f || vector3.y != -2.5f || vector3.z != 3.75f) throw new InvalidOperationException("vector round trip failed");
                ResourceKey key = WireExpect<ResourceKey>(WireRoundTrip(new ResourceKey(UInt64.MaxValue, UInt32.MaxValue, 7)));
                if (key.InstanceId != UInt64.MaxValue || key.TypeId != UInt32.MaxValue || key.GroupId != 7) throw new InvalidOperationException("ResourceKey round trip failed");
                List<object> repeated = new List<object>(); repeated.Add("shared"); repeated.Add(repeated);
                Dictionary<string, object> map = new Dictionary<string, object>(); map.Add("second", repeated); map.Add("first", repeated);
                object[] graph = new object[] { repeated, repeated, map, new int[] { Int32.MinValue, 0, Int32.MaxValue } };
                object[] copy = WireExpect<object[]>(WireRoundTrip(graph)); List<object> copiedList = WireExpect<List<object>>(copy[0]);
                Dictionary<string, object> copiedMap = WireExpect<Dictionary<string, object>>(copy[2]);
                if (!Object.ReferenceEquals(copy[0], copy[1]) || !Object.ReferenceEquals(copiedList, copiedList[1]) ||
                    !Object.ReferenceEquals(copiedMap["first"], copiedList) || !Object.ReferenceEquals(copiedMap["second"], copiedList))
                    throw new InvalidOperationException("graph alias/cycle identity changed");
                int[] copiedNumbers = WireExpect<int[]>(copy[3]);
                if (copiedNumbers.Length != 3 || copiedNumbers[0] != Int32.MinValue || copiedNumbers[2] != Int32.MaxValue) throw new InvalidOperationException("typed array changed");
                InteractionPriority priority = WireExpect<InteractionPriority>(WireRoundTrip(new InteractionPriority(InteractionPriorityLevel.UserDirected, 17.5f)));
                if (priority.Level != InteractionPriorityLevel.UserDirected || priority.Value != 17.5f) throw new InvalidOperationException("EA struct round trip failed");
                SocialInteractionB.Definition dynamicDefinition = new SocialInteractionB.Definition("WireSelfTest", "Wire data", true);
                string dynamicFingerprint = WireDefinitionFingerprint(dynamicDefinition);
                SocialInteractionB.Definition restoredDefinition = WireRestoreDefinition(WireTypeId(dynamicDefinition.GetType()), dynamicFingerprint) as SocialInteractionB.Definition;
                if (restoredDefinition == null || restoredDefinition.Key != "WireSelfTest" || restoredDefinition.Name != "Wire data" || !restoredDefinition.AllowCarryChild)
                    throw new InvalidOperationException("dynamic definition/readonly field round trip failed");
                bool rejected = false;
                try { WireReader invalid = new WireReader("1:xtrailing"); invalid.Token(); invalid.End(); }
                catch (InvalidOperationException) { rejected = true; }
                if (!rejected || WireHash("hello") != 0xa430d84680aabd0bUL) throw new InvalidOperationException("wire integrity self-test failed");
                Log("wire codec selftest passed primitives=16 floatBits=True utf8=True vectors=True resourceKey=True typedArray=True dictionary=True sharedRefs=True cycles=True eaStruct=True dynamicDefinition=True factoryState=True worldReferences=True personalPhoneReferences=True passiveClassAllocation=" + WireCanAllocateClass());
                return true;
            }
            catch (Exception ex) { Log("wire codec selftest failed " + ex.GetType().Name + " " + ex.Message); return false; }
        }
    }
}
