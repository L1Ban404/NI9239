using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Ni9239
{
    public sealed class VirtualChannelDefinition
    {
        public string Name = "", Expression = "";
        public bool Enabled = true;
    }

    // Restricted arithmetic grammar: no scripting, reflection, function calls or code execution.
    // Expressions use the unprocessed physical/previous virtual samples. Each resulting
    // channel subsequently has its own independent coupling and filter configuration.
    public sealed class VirtualChannelProgram
    {
        public const int MaximumFunctions = 32;
        private readonly Node[] expressions;
        private readonly VirtualChannelDefinition[] definitions;
        private readonly uint[] dependencies;
        public int ChannelCount { get { return 4 + definitions.Length; } }

        private VirtualChannelProgram(VirtualChannelDefinition[] values, Node[] nodes, uint[] masks)
        { definitions = values; expressions = nodes; dependencies = masks; }

        public static VirtualChannelDefinition[] CopyDefinitions(VirtualChannelDefinition[] source)
        {
            if (source == null) return new VirtualChannelDefinition[0];
            if (source.Length > MaximumFunctions) throw new ArgumentException("最多支持 32 个函数通道。");
            var result = new VirtualChannelDefinition[source.Length];
            for (int i = 0; i < result.Length; i++)
            {
                if (source[i] == null) throw new ArgumentException("函数通道定义不能为空。");
                string expected = "f" + (i + 1).ToString(CultureInfo.InvariantCulture);
                if (!String.IsNullOrWhiteSpace(source[i].Name) && !String.Equals(source[i].Name.Trim(), expected, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("函数通道必须依次编号为 f1、f2……；当前位置应为 " + expected + "。");
                result[i] = new VirtualChannelDefinition { Name = expected, Expression = (source[i].Expression ?? "").Trim(), Enabled = source[i].Enabled };
            }
            return result;
        }

        public static void Validate(VirtualChannelDefinition[] definitions, bool[] physicalChannels)
        { Compile(definitions, physicalChannels); }

        public static VirtualChannelProgram Compile(VirtualChannelDefinition[] definitions, bool[] physicalChannels)
        {
            bool[] active = SessionIO.NormalizeEnabledChannels(physicalChannels);
            VirtualChannelDefinition[] copy = CopyDefinitions(definitions);
            var nodes = new Node[copy.Length];
            var masks = new uint[copy.Length];
            for (int i = 0; i < copy.Length; i++)
            {
                try
                {
                    var parser = new Parser(copy[i].Expression, i, copy, active, copy[i].Enabled, masks);
                    nodes[i] = parser.Parse(); masks[i] = parser.Dependencies;
                }
                catch (ArgumentException error) { throw new ArgumentException(copy[i].Name + "：" + error.Message, error); }
            }
            return new VirtualChannelProgram(copy, nodes, masks);
        }

        // Virtual voltage ranges are arbitrary; clipping is inherited from the
        // measured physical dependencies, never inferred from a virtual amplitude.
        public void PropagateClipping(bool[] clipped)
        {
            if (clipped == null || clipped.Length < ChannelCount) throw new ArgumentException("削顶标记缓冲区不完整。");
            uint physical = 0; for (int c = 0; c < 4; c++) if (clipped[c]) physical |= 1U << c;
            for (int i = 0; i < definitions.Length; i++) clipped[4 + i] = definitions[i].Enabled && (dependencies[i] & physical) != 0;
        }

        public void Evaluate(double[] values)
        {
            if (values == null || values.Length < ChannelCount) throw new ArgumentException("函数通道的样本缓冲区不完整。");
            for (int i = 0; i < expressions.Length; i++)
            {
                values[4 + i] = 0;
                if (!definitions[i].Enabled) continue;
                try
                {
                    double value = expressions[i].Value(values);
                    if (!SessionIO.Finite(value)) throw new InvalidDataException("计算结果不是有限数值。");
                    values[4 + i] = value;
                }
                catch (InvalidDataException error) { throw new InvalidDataException(definitions[i].Name + "：" + error.Message + " 已停止本次处理。", error); }
            }
        }

        private abstract class Node { internal abstract double Value(double[] values); }
        private sealed class Number : Node
        {
            private readonly double number;
            internal Number(double value) { number = value; }
            internal override double Value(double[] values) { return number; }
        }
        private sealed class Channel : Node
        {
            private readonly int index;
            internal Channel(int value) { index = value; }
            internal override double Value(double[] values)
            {
                double value = values[index];
                if (!SessionIO.Finite(value)) throw new InvalidDataException("引用通道包含非有限值。");
                return value;
            }
        }
        private sealed class Operation : Node
        {
            private readonly char operation;
            private readonly Node left, right;
            internal Operation(char op, Node a, Node b) { operation = op; left = a; right = b; }
            internal override double Value(double[] values)
            {
                double a = left.Value(values), b = right.Value(values), result;
                if (operation == '+') result = a + b;
                else if (operation == '-') result = a - b;
                else if (operation == '*') result = a * b;
                else
                {
                    if (b == 0) throw new InvalidDataException("除数为零。");
                    result = a / b;
                }
                if (!SessionIO.Finite(result)) throw new InvalidDataException("计算溢出或结果非有限。");
                return result;
            }
        }
        private sealed class Parser
        {
            private readonly string text;
            private readonly int functionIndex;
            private readonly VirtualChannelDefinition[] definitions;
            private readonly bool[] physical;
            private readonly bool requireActive;
            private readonly uint[] earlierDependencies;
            internal uint Dependencies;
            private int position, depth;
            internal Parser(string expression, int index, VirtualChannelDefinition[] funcs, bool[] channels, bool enabled, uint[] masks)
            { text = expression; functionIndex = index; definitions = funcs; physical = channels; requireActive = enabled; earlierDependencies = masks; }
            internal Node Parse()
            {
                if (String.IsNullOrWhiteSpace(text)) throw Error("请输入算术表达式。");
                if (text.Length > 4096) throw Error("表达式不能超过 4096 个字符。");
                Node result = Sum(); Skip();
                if (position != text.Length) throw Error("仅支持通道、常数、括号与 + - * / 运算。");
                return result;
            }
            private Node Sum()
            {
                Node result = Product(); Skip();
                while (position < text.Length && (text[position] == '+' || text[position] == '-'))
                { char op = text[position++]; result = MakeOperation(op, result, Product()); Skip(); }
                return result;
            }
            private Node Product()
            {
                Node result = Primary(); Skip();
                while (position < text.Length && (text[position] == '*' || text[position] == '/'))
                { char op = text[position++]; result = MakeOperation(op, result, Primary()); Skip(); }
                return result;
            }
            private Node Primary()
            {
                Skip(); if (++depth > 64) throw Error("嵌套运算不能超过 64 层。");
                try
                {
                    if (position >= text.Length) throw Error("表达式不完整。");
                    char value = text[position];
                    if (value == '+' || value == '-')
                    { position++; Node operand = Primary(); return value == '+' ? operand : MakeOperation('-', new Number(0), operand); }
                    if (value == '(')
                    {
                        position++; Node inside = Sum(); Skip();
                        if (position >= text.Length || text[position] != ')') throw Error("缺少右括号。");
                        position++; return inside;
                    }
                    if (Char.IsLetter(value)) return Identifier();
                    if (Char.IsDigit(value) || value == '.') return Literal();
                    throw Error("此处应为通道名、数值或括号。");
                }
                finally { depth--; }
            }
            private Node Identifier()
            {
                int first = position;
                while (position < text.Length && Char.IsLetterOrDigit(text[position])) position++;
                string name = text.Substring(first, position - first).ToLowerInvariant();
                int index;
                if (name.Length == 3 && name[0] == 'a' && name[1] == 'i' && name[2] >= '0' && name[2] <= '3')
                {
                    index = name[2] - '0';
                    if (requireActive && !physical[index]) throw Error("引用的 " + name + " 已关闭，请先打开采样通道。");
                    Dependencies |= 1U << index;
                    return new Channel(index);
                }
                if (name.Length > 1 && name[0] == 'f' && Int32.TryParse(name.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out index) && index > 0 && name == "f" + index.ToString(CultureInfo.InvariantCulture))
                {
                    if (index > functionIndex) throw Error("只能引用此前已定义的函数；不允许自身、后续引用或循环依赖。");
                    if (requireActive && !definitions[index - 1].Enabled) throw Error("引用的 " + name + " 已关闭，请先启用该函数通道。");
                    Dependencies |= earlierDependencies[index - 1];
                    return new Channel(3 + index);
                }
                throw Error("未知通道 " + name + "；物理通道名为 ai0..ai3，函数通道名为 f1、f2……。");
            }
            private Node Literal()
            {
                int first = position;
                while (position < text.Length && (Char.IsDigit(text[position]) || text[position] == '.')) position++;
                if (position < text.Length && (text[position] == 'e' || text[position] == 'E'))
                {
                    position++;
                    if (position < text.Length && (text[position] == '+' || text[position] == '-')) position++;
                    while (position < text.Length && Char.IsDigit(text[position])) position++;
                }
                double number;
                if (!Double.TryParse(text.Substring(first, position - first), NumberStyles.Float, CultureInfo.InvariantCulture, out number) || !SessionIO.Finite(number))
                    throw Error("常数格式无效或超出数值范围。");
                return new Number(number);
            }
            private Node MakeOperation(char operation, Node left, Node right)
            {
                if (operation == '/' && right is Number && right.Value(null) == 0) throw Error("除数恒为零。");
                var result = new Operation(operation, left, right);
                if (left is Number && right is Number)
                {
                    try { return new Number(result.Value(null)); }
                    catch (InvalidDataException error) { throw Error(error.Message); }
                }
                return result;
            }
            private void Skip() { while (position < text.Length && Char.IsWhiteSpace(text[position])) position++; }
            private ArgumentException Error(string message) { return new ArgumentException(message + "（位置 " + (position + 1).ToString(CultureInfo.InvariantCulture) + "）"); }
        }
    }
}
