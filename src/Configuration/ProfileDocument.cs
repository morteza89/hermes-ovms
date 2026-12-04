using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace HermesOvms.Configuration;

internal sealed class ProfileDocument
{
    internal string Text { get; private set; }
    private YamlMappingNode root = new();
    private readonly Dictionary<long,int> flowEnds=[];
    private string Newline => Text.Contains("\r\n") ? "\r\n" : "\n";
    internal ProfileDocument(string text) { Text = text; Parse(); }
    private void Parse()
    {
        try
        {
            if (Text.Length > 2_000_000) throw new InvalidDataException("Configuration exceeds size limit.");
            var parser = new Parser(new StringReader(Text));
            flowEnds.Clear();var openings=new Stack<(long Start,bool Flow)>();
            while (parser.MoveNext())
            {
                if (parser.Current is AnchorAlias or DocumentStart { IsImplicit: false } || parser.Current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                    throw new InvalidDataException("Explicit documents, YAML tags and aliases require manual review.");
                if(parser.Current is MappingStart mapStart)openings.Push((mapStart.Start.Index,mapStart.Style==MappingStyle.Flow));
                if(parser.Current is SequenceStart seqStart)openings.Push((seqStart.Start.Index,seqStart.Style==SequenceStyle.Flow));
                if(parser.Current is MappingEnd or SequenceEnd){var opening=openings.Pop();if(opening.Flow){var position=(int)parser.Current.Start.Index;var closer=parser.Current is MappingEnd?'}':']';if(position>=Text.Length || Text[position]!=closer)throw new InvalidDataException("Unrecognized flow delimiter.");flowEnds[opening.Start]=position+1;}}
            }
            var yaml = new YamlStream(); yaml.Load(new StringReader(Text));
            root = yaml.Documents.Count == 0 ? new() : yaml.Documents.Count == 1 && yaml.Documents[0].RootNode is YamlMappingNode map ? map : throw new InvalidDataException("Expected one configuration mapping.");
        }
        catch (YamlException) { throw new InvalidDataException("Invalid or ambiguous YAML configuration."); }
    }
    internal YamlNode? Node(string path)
    {
        YamlNode current = root;
        foreach (var key in path.Split('.'))
        {
            if (current is not YamlMappingNode map) throw new InvalidDataException("Unexpected configuration section type.");
            if (!map.Children.TryGetValue(new YamlScalarNode(key), out var next)) return null;
            current = next;
        }
        return current;
    }
    private int Start(YamlNode node) => checked((int)node.Start.Index);
    private int End(YamlNode node) => node switch {
        YamlMappingNode {Style:MappingStyle.Flow} or YamlSequenceNode {Style:SequenceStyle.Flow} => flowEnds[node.Start.Index],
        YamlSequenceNode seq when seq.Children.Count>0 => End(seq.Children.Last()),
        YamlMappingNode map when map.Children.Count>0 => End(map.Children.Last().Value),
        _ => checked((int)node.End.Index)};
    internal string? Raw(string path) => Node(path) is { } node ? Text[Start(node)..End(node)].TrimEnd('\r','\n',' ') : null;
    private int LineStart(int offset) => offset == 0 ? 0 : Text.LastIndexOf('\n', offset-1)+1;
    private void Splice(int first, int last, string value) { Text = Text[..first]+value+Text[last..]; Parse(); }
    internal bool RemoveMember(string path,string member)
    {
        if(Node(path) is not YamlSequenceNode seq)return false;
        var matches=seq.Children.OfType<YamlScalarNode>().Where(item=>item.Value==member).ToArray();if(matches.Length!=1)return false;
        var item=matches[0];var index=seq.Children.IndexOf(item);
        if(seq.Children.Count==1){Set(path,"[]");return true;}
        if(seq.Style==SequenceStyle.Flow)
        {
            var start=Start(item);var end=End(item);
            if(index==0){var next=Start(seq.Children[1]);if(Text[end..next].Trim()!=",")return false;end=next;}
            else{var previous=End(seq.Children[index-1]);if(Text[previous..start].Trim()!=",")return false;start=previous;}
            Splice(start,end,"");return true;
        }
        var first=LineStart(Start(item));var last=Text.IndexOf('\n',End(item));if(last<0)last=Text.Length;
        if(Text[first..Start(item)].Trim()!="-" || Text[End(item)..last].Trim()!="")return false;
        Splice(first,Math.Min(Text.Length,last+1),"");return true;
    }
    internal void Set(string path, string? value)
    {
        var keys = path.Split('.'); var parent = root;
        for (var index=0; index<keys.Length; index++)
        {
            var pair = parent.Children.FirstOrDefault(entry => entry.Key is YamlScalarNode scalar && scalar.Value == keys[index]);
            if (pair.Key == null)
            {
                if (value == null) return;
                if (parent.Style == MappingStyle.Flow) throw new InvalidDataException("Adding to an inline mapping requires review.");
                var first = parent.Children.FirstOrDefault().Key;
                var offset = first == null ? Text.Length : LineStart(Start(first));
                int indent = first == null ? 0 : Start(first)-offset;
                var block = new StringBuilder();
                if (offset>0 && Text[offset-1]!='\n') throw new IOException("Cannot append without altering an existing line ending.");
                for (var level=index; level<keys.Length; level++)
                {
                    block.Append(' ',indent+2*(level-index)).Append(keys[level]).Append(':');
                    if (level+1==keys.Length) block.Append(' ').Append(value);
                    block.Append(Newline);
                }
                Splice(offset,offset,block.ToString()); return;
            }
            if (index+1 != keys.Length) { parent = pair.Value as YamlMappingNode ?? throw new InvalidDataException("Expected a block mapping."); continue; }
            if (value != null)
            {
                var length = Raw(path)!.Length;
                Splice(Start(pair.Value),Start(pair.Value)+length,value); return;
            }
            if (parent.Style == MappingStyle.Flow) throw new InvalidDataException("Removing from an inline mapping requires review.");
            var begin=LineStart(Start(pair.Key)); var end=Start(pair.Value)+(Raw(path)?.Length??0);
            if (Text[begin..Start(pair.Key)].Trim().Length!=0) throw new InvalidDataException("Unsupported key layout.");
            var newline=Text.IndexOf('\n',end); if (newline<0) newline=Text.Length;
            if (Text[end..newline].Trim().Length>0) throw new InvalidDataException("Owned entry has a trailing edit.");
            Splice(begin,Math.Min(Text.Length,newline+1),""); return;
        }
    }
}