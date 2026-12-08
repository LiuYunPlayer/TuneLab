using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TuneLab.Foundation;
using static TuneLab.GUI.Controllers.IValueControllerExtension;

namespace TuneLab.GUI.Controllers;

public interface IDataValueController<T> : IValueController<T>
{
    IActionEvent ValueWillChange { get; }
}

public static class IDataValueControllerExtension
{
    public static IDataValueController<U> Select<T, U>(this IDataValueController<T> valueController, Func<T, U> to, Func<U, T> from)
    {
        return new SelectController<T, U>(valueController, to, from);
    }

    class SelectController<T, U>(IDataValueController<T> valueController, Func<T, U> to, Func<U, T> from) : IValueControllerExtension.SelectController<T, U>(valueController, to, from), IDataValueController<U>
    {
        public IActionEvent ValueWillChange => valueController.ValueWillChange;
    }

    public static IDataValueController<T> Select<T>(this IDataValueController<T> valueController, Func<T, T> to)
    {
        return new SelectController<T, T>(valueController, to, x => x);
    }

    public static void Bind<T>(this IDataValueController<T> controller, IHolder<IDataProperty<T>> propertyHolder, DisposableManager? context = null) where T : notnull
    {
        var binding = new DataPropertyHolderBinding<T>(controller, propertyHolder);
        context?.Add(binding);
    }

    // 把一个固定的 IDataProperty<T> 直接绑定到控件（属性面板逐字段绑定用）。
    // 字段对象由面板在 SetConfig 时一次性创建，对象切换时整面板重建，故用常量 provider（事件永不触发）即可。
    public static void BindDataProperty<T>(this IDataValueController<T> controller, IDataProperty<T> property, DisposableManager? context = null) where T : notnull
    {
        controller.Bind(new ConstantHolder<IDataProperty<T>>(property), context);
    }

    class ConstantHolder<T>(T value) : IHolder<T>
    {
        public IActionEvent WillModify => mNever;
        public IActionEvent Modified => mNever;
        public T? Value => value;
        readonly ActionEvent mNever = new();
    }

    class DataPropertyHolderBinding<T> : IDisposable where T : notnull
    {
        public DataPropertyHolderBinding(IDataValueController<T> controller, IHolder<IDataProperty<T>> propertyHolder)
        {
            mController = controller;
            mPropertyHolder = propertyHolder;
            // 一次编辑 = 第一次真正改值 → ValueCommitted。ValueWillChange 不作开始：文本类控件获得焦点就发它，而获得焦点
            // 不等于在改——只聚焦、不输入的文本框不能算进行中的操作（别处的写入方会被一个忘了失焦的框挡住），也不该留下
            // 撤销步骤。开始时做三件事（BeginEdit）：
            // · 登记一次进行中的操作（见 IDataObject.BeginOperation）：编辑期间别处的写入方据此让路；
            // · 套一层 merge：中间态（每帧/每键的 Set）被纳入同一作用域，只发 canIgnore 中间通知、不发结果态，直到 ValueCommitted
            //   退出 merge 才发一次结果态。使"结果态 Modified = 用户提交"语义成立——面板重算（订阅结果态）只在提交时触发、
            //   拖动/输入过程中不触发；并把整段编辑归为一个撤销单元；
            // · 捕获 mHead，且必须在 BeginMergeNotify 之后：DiscardTo(mHead) 只回退本次编辑写入的值，绝不能把 BeginMergeNotify
            //   命令一并回退——否则 merge 作用域被撤销、flag 归 0，此后每次 Set 都发结果态（merge 形同虚设）。
            mController.ValueChanged.Subscribe(() =>
            {
                // 编辑全程只认开始时的那个字段：途中 Holder 换了字段，这次编辑照样收尾在原字段上（见 mEditing）。
                var property = mEditing ?? Property;
                if (property == null)
                    return;

                if (!mMerging)
                    BeginEdit(property);

                var value = mController.Value;
                property.DiscardTo(mHead);
                property.Set(value);
            }, s);

            mController.ValueCommitted.Subscribe(FinishEdit, s);

            // 跟随属性内容变化刷新控件显示。订阅带 canIgnore 的形式，中间态(canIgnore==true)与结果态都刷新，
            // 使本控件能实时反映他处编辑（如钢琴窗拖动）对同一属性的中间过程，而不必等其提交。
            // 会发中间态的只有拖拽类控件，自编辑时回灌同值无害；文本框编辑全程不发中间态，故无光标干扰之虞。
            // （注：这只刷新本字段控件的显示，与"面板重算只在提交时触发"无关——后者是另一处订阅结果态的消费者。）
            mPropertyHolder.When(p => p.Modified.AsEverytime()).Subscribe(_ => Refresh(), s);

            mPropertyHolder.Modified.Subscribe(Refresh, s);

            Refresh();
        }

        public void Dispose()
        {
            // 兜底：编辑中途绑定被释放（如编辑时切换选中导致控件重绑）时按失焦收尾——改过就提交、没改就撤掉括号。
            // 只结束 merge 不收尾的话，这次编辑的命令留在未提交栈里，工程从此提交不了（别处的写入方也一直被挡）。
            mDisposing = true;
            FinishEdit();
            EndOperation();
            s.DisposeAll();
        }

        // 退出编辑 merge（幂等）：仅在已进入时 EndMergeNotify，避免无配对的多发。
        void EndMerge()
        {
            if (!mMerging)
                return;

            mMerging = false;
            mEditing?.EndMergeNotify();
        }

        // 结束这次编辑：改过就提交成一个撤销步骤，改回原值（Set 不压命令）就把剩下的一对 merge 括号撤掉、不留空步骤。
        // 没开始过（只聚焦了一下）什么都不做。提交之后才结束操作登记：操作结束时数据已落定。
        void FinishEdit()
        {
            if (!mMerging || mEditing is not { } property)
                return;

            bool changed = property.Head != mHead;
            EndMerge();
            if (changed)
                property.Commit();
            else
                property.DiscardTo(mStartHead);
            mEditing = null;
            EndOperation();
            // 编辑途中 Holder 换了字段：换的那一刻控件正在编辑（如文本框有焦点）、刷新被它跳过了——收尾后按当前字段补一次。
            if (!mDisposing && !ReferenceEquals(Property, property))
                Refresh();
        }

        void BeginEdit(IDataProperty<T> property)
        {
            mEditing = property;
            mOperation = property.BeginOperation();
            mStartHead = property.Head;
            property.BeginMergeNotify();
            mMerging = true;
            mHead = property.Head;
        }

        void EndOperation()
        {
            mOperation?.Dispose();
            mOperation = null;
        }

        // 按三态分派：原始值为 Multiple→DisplayMultiple、Invalid→DisplayNull，否则 coerce 成 T 走 Display。
        // 字段（PropertyField）经 IRawValueProperty 暴露未 coerce 的原始值；非该来源的退化为只看有无 Property。
        void Refresh()
        {
            var property = Property;
            if (property == null)
            {
                mController.DisplayNull();
                return;
            }

            if (property is IRawValueProperty raw)
            {
                var value = raw.RawValue;
                if (value.IsMultiple())
                {
                    mController.DisplayMultiple();
                    return;
                }
                if (value.IsNull())
                {
                    mController.DisplayNull();
                    return;
                }
            }

            mController.Display(property.Value);
        }

        IDataProperty<T>? Property => mPropertyHolder.Value;

        Head mHead;
        bool mMerging;
        IDisposable? mOperation;
        bool mDisposing;
        IDataProperty<T>? mEditing;   // 这次编辑开始时的字段（编辑中才有）：收尾一律落在它上面，不随 Holder 换字段而换
        Head mStartHead;   // 开始编辑前（BeginMergeNotify 之前）的位置：没改动时撤回到这里
        readonly DisposableManager s = new();

        readonly IDataValueController<T> mController;
        readonly IHolder<IDataProperty<T>> mPropertyHolder;
    }
}
