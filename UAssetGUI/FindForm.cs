using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UAssetGUI
{
    public partial class FindForm : Form, ILocalizable
    {
        public string SearchTerm = string.Empty;
        public bool UseRegex = false;
        public Regex RegularExpression;
        public bool CaseSensitive = false;
        public SearchDirection CurrentSearchDirection = SearchDirection.Forward;

        public FindForm()
        {
            InitializeComponent();
            progressBar1.Visible = false;
            searchDirForwardButton.Tag = SearchDirection.Forward;
            searchDirBackwardButton.Tag = SearchDirection.Backward;
            searchDirForwardButton.Checked = true;
        }

        private Form1 BaseForm;
        private void FindForm_Load(object sender, EventArgs e)
        {
            if (this.Owner is Form1) BaseForm = (Form1)this.Owner;

            UAGPalette.RefreshTheme(this);
            this.AdjustFormPosition();
        }

        public void Localize()
        {
            this.Text = UAGConfig.GetString("FindForm.WindowName");
            this.searchForLabel.Text = UAGConfig.GetString("FindForm.SearchFor");
            this.optionsGroupBox.Text = UAGConfig.GetString("FindForm.Options");
            this.caseSensitiveCheckBox.Text = UAGConfig.GetString("FindForm.Options.CaseSensitive");
            this.useRegexCheckBox.Text = UAGConfig.GetString("FindForm.Options.UseRegex");
            this.searchDirectionGroupBox.Text = UAGConfig.GetString("FindForm.SearchDirection");
            this.searchDirForwardButton.Text = UAGConfig.GetString("FindForm.SearchDirection.Forward");
            this.searchDirBackwardButton.Text = UAGConfig.GetString("FindForm.SearchDirection.Backward");
            this.nextButton.Text = UAGConfig.GetString("FindForm.Button.Next");
            this.closeButton.Text = UAGConfig.GetString("Generic.Button.Close");
        }

        private void SyncSettings()
        {
            SearchTerm = searchForBox.Text.Trim();
            CaseSensitive = caseSensitiveCheckBox.Checked;
            UseRegex = useRegexCheckBox.Checked;
            CurrentSearchDirection = (SearchDirection)(searchDirectionGroupBox.Controls.OfType<RadioButton>().FirstOrDefault(n => n.Checked).Tag);

            if (UseRegex)
            {
                RegexOptions ourOptions = RegexOptions.Compiled | RegexOptions.Multiline;
                if (!CaseSensitive) ourOptions |= RegexOptions.IgnoreCase;
                RegularExpression = new Regex(SearchTerm, ourOptions);
            }
        }

        private void closeButton_Click(object sender, EventArgs e)
        {
            if (ts != null) ts.Cancel();
            this.Dispose();
        }

        private bool DoesTextQualify(string txt)
        {
            if (UseRegex) return RegularExpression.IsMatch(txt);
            return CaseSensitive ? txt.Contains(SearchTerm) : (txt.IndexOf(SearchTerm, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void TraverseToPopulatePreviouslyExpandedNodes(ISet<TreeNode> previouslyExpandedNodes, TreeNodeCollection nodes)
        {
            foreach (TreeNode node in nodes)
            {
                if (node.IsExpanded) previouslyExpandedNodes.Add(node);
                TraverseToPopulatePreviouslyExpandedNodes(previouslyExpandedNodes, node.Nodes);
            }
        }

        private void PerformSearch(CancellationToken cancelToken)
        {
            // this method simply searches through GUI elements
            // this is obviously a bad solution, and is quite slow
            // ideally would search through the underlying data structures directly instead

            bool foundSomething = false; bool wasCanceled = false; TreeNode originalNode = null; TreeNode examiningNode = null; int minRow = -1;

            ISet<TreeNode> previouslyExpandedNodes = new HashSet<TreeNode>();

            UAGUtils.InvokeUI(() =>
            {
                progressBar1.Visible = true;
                progressBar1.Value = 0;
                progressBar1.Maximum = BaseForm.treeView1.GetNodeCount(true);
                BaseForm.dataGridView1.SuspendLayout();
                BaseForm.treeView1.SuspendLayout();
                BaseForm.treeView1.BeginUpdate();

                originalNode = BaseForm.treeView1.SelectedNode;
                examiningNode = BaseForm.treeView1.SelectedNode;
                minRow = BaseForm.dataGridView1.SelectedRows.Count > 0 ? BaseForm.dataGridView1.SelectedRows[0].Index : (BaseForm.dataGridView1.SelectedCells.Count > 0 ? BaseForm.dataGridView1.SelectedCells[0].RowIndex : -1);

                // store previously expanded nodes; could take a second
                TraverseToPopulatePreviouslyExpandedNodes(previouslyExpandedNodes, BaseForm.treeView1.Nodes);
            });

            try
            {
                while (examiningNode != null)
                {
                    if (cancelToken.IsCancellationRequested)
                    {
                        foundSomething = false; wasCanceled = true;
                        MessageBox.Show(UAGConfig.GetString("Generic.Prompt.OperationCanceled"));
                        break;
                    }

                    UAGUtils.InvokeUI(() =>
                    {
                        // if binary, then skip this one to avoid flashing
                        while (examiningNode != null && examiningNode is PointingTreeNode && (((PointingTreeNode)examiningNode).Type == PointingTreeNodeType.ByteArray || ((PointingTreeNode)examiningNode).Type == PointingTreeNodeType.KismetByteArray))
                        {
                            if (progressBar1.Value < progressBar1.Maximum) progressBar1.Value++;
                            examiningNode = UAGFindUtils.GetNextNode(examiningNode, CurrentSearchDirection, previouslyExpandedNodes, BaseForm.tableEditor);
                        }
                        if (examiningNode == null) return;

                        // if dynamic tree, expand
                        if (examiningNode is PointingTreeNode ptn)
                        {
                            if (!ptn.ChildrenInitialized)
                            {
                                BaseForm.tableEditor.FillOutSubnodes(ptn, false);
                            }
                        }

                        BaseForm.treeView1.SelectedNode = examiningNode;
                        BaseForm.UpdateModeFromSelectedNode(examiningNode);

                        // check node name
                        if (DoesTextQualify(examiningNode.Text) && examiningNode != originalNode)
                        {
                            foundSomething = true;
                            return;
                        }

                        // check dgv
                        if (BaseForm.dataGridView1 != null && BaseForm.dataGridView1.Enabled && BaseForm.dataGridView1.Visible && BaseForm.dataGridView1.Rows.Count > 0)
                        {
                            int rowNum = CurrentSearchDirection == SearchDirection.Forward ? 0 : BaseForm.dataGridView1.Rows.Count - 1;
                            bool isSatisfied = false;
                            while (!isSatisfied)
                            {
                                int oldRowNum = rowNum;

                                rowNum += CurrentSearchDirection == SearchDirection.Forward ? 1 : -1;
                                isSatisfied = CurrentSearchDirection == SearchDirection.Forward ? rowNum >= BaseForm.dataGridView1.Rows.Count : rowNum < 0;

                                DataGridViewRow row = BaseForm.dataGridView1.Rows[oldRowNum];
                                if (minRow >= 0 && CurrentSearchDirection == SearchDirection.Forward && oldRowNum <= minRow) continue;
                                if (minRow >= 0 && CurrentSearchDirection == SearchDirection.Backward && oldRowNum >= minRow) continue;

                                if (row == null || row.Cells == null) continue;
                                foreach (DataGridViewCell cell in row.Cells)
                                {
                                    if (cell == null || cell.Value == null) continue;

                                    if (DoesTextQualify(cell.Value.ToString()))
                                    {
                                        if (!cell.Displayed) BaseForm.dataGridView1.FirstDisplayedScrollingRowIndex = row.Index;
                                        BaseForm.treeView1.SelectedNode.EnsureVisible();
                                        row.Selected = true;
                                        cell.Selected = true;
                                        foundSomething = true;
                                    }

                                    if (foundSomething) return;
                                }

                                if (foundSomething) return;
                            }
                        }

                        if (foundSomething) return;
                        minRow = -1;

                        if (progressBar1.Value < progressBar1.Maximum) progressBar1.Value++;
                        examiningNode = UAGFindUtils.GetNextNode(examiningNode, CurrentSearchDirection, previouslyExpandedNodes, BaseForm.tableEditor);
                    });

                    if (foundSomething) break;
                }
            }
            finally
            {
                UAGUtils.InvokeUI(() =>
                {
                    progressBar1.Value = progressBar1.Maximum;
                    BaseForm.dataGridView1.ResumeLayout();
                    BaseForm.treeView1.ResumeLayout();
                    BaseForm.treeView1.EndUpdate();

                    if (!foundSomething)
                    {
                        BaseForm.treeView1.SelectedNode = originalNode;
                        BaseForm.UpdateModeFromSelectedNode(originalNode);
                        if (!wasCanceled) MessageBox.Show(string.Format(UAGConfig.GetString("Generic.Prompt.ResultsFound"), 0));
                    }
                });
            }
        }

        private readonly CancellationTokenSource ts = new CancellationTokenSource();
        private void nextButton_Click(object sender, EventArgs e)
        {
            SyncSettings();
            if (BaseForm.tableEditor == null || BaseForm.tableEditor.asset == null) return;

            Task.Run(() =>
            {
                PerformSearch(ts.Token);
            });
        }
    }

    public enum SearchDirection
    {
        Forward,
        Backward
    }

    public static class UAGFindUtils
    {
        public static TreeNode GetLastNode(TreeNode node, TableHandler handler)
        {
            // if dynamic tree, expand
            if (node is PointingTreeNode ptn)
            {
                if (!ptn.ChildrenInitialized)
                {
                    handler.FillOutSubnodes(ptn, false);
                }
            }

            if (node.Nodes.Count == 0) return node;
            return GetLastNode(node.Nodes[node.Nodes.Count - 1], handler);
        }

        public static TreeNode GetNextNode(TreeNode node, SearchDirection dir, ISet<TreeNode> previouslyExpandedNodes, TableHandler handler, bool canGoDown = true)
        {
            if (node == null) return null;

            if (dir == SearchDirection.Forward)
            {
                if (node.Nodes.Count != 0 && canGoDown) return node.Nodes[0]; // go down one

                // we don't need this node anymore
                if (previouslyExpandedNodes.Contains(node))
                {
                    node.Expand();
                }
                else
                {
                    node.Collapse();
                }

                if (node.NextNode != null) return node.NextNode; // go forward one
                return GetNextNode(node.Parent, dir, previouslyExpandedNodes, handler, false); // go up one
            }
            else if (dir == SearchDirection.Backward)
            {
                // we don't need this node anymore
                if (previouslyExpandedNodes.Contains(node))
                {
                    node.Expand();
                }
                else
                {
                    node.Collapse();
                }

                if (node.PrevNode != null && node.PrevNode.Nodes.Count != 0) return GetLastNode(node.PrevNode, handler); // go backwards one (to previous sibling's last descendant)
                if (node.PrevNode != null) return node.PrevNode; // go backwards one (to previous sibling directly)
                return node.Parent; // go up one (to parent)
            }

            return null;
        }
    }
}
