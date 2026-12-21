/*
 * This file is part of the Buildings and Habitats object Model (BHoM)
 * Copyright (c) 2015 - 2027, the respective contributors. All rights reserved.
 *
 * Each contributor holds copyright over their respective contributions.
 * The project versioning (Git) records all such contribution source information.
 *                                           
 *                                                                              
 * The BHoM is free software: you can redistribute it and/or modify         
 * it under the terms of the GNU Lesser General Public License as published by  
 * the Free Software Foundation, either version 3.0 of the License, or          
 * (at your option) any later version.                                          
 *                                                                              
 * The BHoM is distributed in the hope that it will be useful,              
 * but WITHOUT ANY WARRANTY; without even the implied warranty of               
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the                 
 * GNU Lesser General Public License for more details.                          
 *                                                                            
 * You should have received a copy of the GNU Lesser General Public License     
 * along with this code. If not, see <https://www.gnu.org/licenses/lgpl-3.0.html>.      
 */

using System;
using BH.Engine.Adapter;
using BH.oM.Adapters.ETABS;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BH.oM.Structure.Elements;
using BH.oM.Structure.Fragments;
using BH.oM.Structure.SurfaceProperties;
using BH.Engine.Adapters.ETABS;
using BH.Engine.Base;
using BH.oM.Geometry;
using BH.Engine.Geometry;
using BH.oM.Adapters.ETABS.Elements;
using BH.Engine.Structure;
using BH.Engine.Spatial;


namespace BH.Adapter.ETABS
{
#if Debug16 || Release16
    public partial class ETABS2016Adapter : BHoMAdapter
#elif Debug17 || Release17
   public partial class ETABS17Adapter : BHoMAdapter
#else
    public partial class ETABSAdapter : BHoMAdapter
#endif
    {
        /***************************************************/
        /***    Read Methods                             ***/
        /***************************************************/

        private List<Panel> ReadPanel(List<string> ids = null)
        {
            List<Panel> panelList = new List<Panel>();

            Dictionary<string, ISurfaceProperty> bhomProperties = GetCachedOrReadAsDictionary<string, ISurfaceProperty>();
            int nameCount = 0;
            string[] nameArr = { };
            m_model.AreaObj.GetNameList(ref nameCount, ref nameArr);

            //Remove the Opening Objects from the Panels List
            bool isOpening = false;
            List<string> nameList=nameArr.Where(panelName => {
                m_model.AreaObj.GetOpening(panelName, ref isOpening);
                return !isOpening;}).ToList();
            //Remove the loaded null areas, which are pulled as ContourLoads
            HashSet<string> loadedNullAreas = LoadedNullAreaNames();
            nameList = nameList
                .Where(panelName => !loadedNullAreas.Contains(panelName))
                .ToList();

            //Update number of Panels after removing the Opening Objects and loaded null areas
            nameCount = nameList.Count;

            ids = FilterIds(ids, nameList);

            //Properties with modifiers assigned to the area objects, keyed by property name and combined modifiers
            Dictionary<string, ISurfaceProperty> modifiedProperties = new Dictionary<string, ISurfaceProperty>();

            foreach (string id in ids)
            {
                ETABSId etabsId = new ETABSId();
                etabsId.Id = id;

                string propertyName = "";

                m_model.AreaObj.GetProperty(id, ref propertyName);

                ISurfaceProperty panelProperty = null;
                if (propertyName != "None")
                {
                    panelProperty = PropertyWithObjectModifiers(id, propertyName, bhomProperties[propertyName], bhomProperties, modifiedProperties);
                }

                string bhomName = GetBhomNameFromEtabsId(id);

                Panel panel = new Panel() { Name = bhomName };
                Polyline pl = GetPanelPerimeter(id);

                panel.ExternalEdges = pl.SubParts().Select(x => new Edge { Curve = x }).ToList();

                panel.Property = panelProperty;
                string PierName = "";
                string SpandrelName = "";
                m_model.AreaObj.GetPier(id, ref PierName);
                m_model.AreaObj.GetSpandrel(id, ref SpandrelName);
                panel = panel.SetSpandrel(new Spandrel { Name = SpandrelName });
                panel = panel.SetPier(new Pier { Name = PierName });

                double orientation = 0;
                bool advanced = false;
                m_model.AreaObj.GetLocalAxes(id, ref orientation, ref advanced);

                panel = panel.SetLocalOrientation(Convert.FromCSILocalX(panel.Normal(), orientation));

                //Label and story
                string label = "";
                string story = "";
                string guid = null;
                if (m_model.AreaObj.GetLabelFromName(id, ref label, ref story) == 0)
                {
                    etabsId.Label = label;
                    etabsId.Story = story;
                }

#if !(Debug16 || Release16 || Debug17 || Release17)

                if (panel != null) {
                    // Get the groups the panel is assigned to
                    int numGroups = 0;
                    string[] groupNames = new string[0];
                    if (m_model.AreaObj.GetGroupAssign(id, ref numGroups, ref groupNames) == 0)
                    {
                        foreach (string grpName in groupNames)
                            panel.Tags.Add(grpName);
                    }
                }
#endif

                if (m_model.AreaObj.GetGUID(id, ref guid) == 0)
                    etabsId.PersistentId = guid;

                panel.SetAdapterId(etabsId);
                panelList.Add(panel);
            }

            return panelList;
        }

        /***************************************************/

        private Polyline GetPanelPerimeter(string id)
        {
            string[] pName = null;
            int pointCount = 0;
            double pX1 = 0;
            double pY1 = 0;
            double pZ1 = 0;
            m_model.AreaObj.GetPoints(id, ref pointCount, ref pName);
            List<Point> pts = new List<Point>();
            for (int j = 0; j < pointCount; j++)
            {
                m_model.PointObj.GetCoordCartesian(pName[j], ref pX1, ref pY1, ref pZ1);
                pts.Add(new Point() { X = pX1, Y = pY1, Z = pZ1 });
            }
            pts.Add(pts[0]);

            Polyline pl = new Polyline() { ControlPoints = pts };

            return pl;
        }

        /***************************************************/

        //Stiffness modifiers can be assigned to the area object as well as to its property, and ETABS multiplies the two.
        //A BHoM Panel has no modifiers of its own, so a copy of the property is returned carrying the combined modifiers.
        //Area objects with the same property and the same combined modifiers share one copy.
        private ISurfaceProperty PropertyWithObjectModifiers(string id, string propertyName, ISurfaceProperty property, Dictionary<string, ISurfaceProperty> bhomProperties, Dictionary<string, ISurfaceProperty> modifiedProperties)
        {
            double[] objectModifiers = null;

            if (property == null || m_model.AreaObj.GetModifiers(id, ref objectModifiers) != 0)
                return property;

            if (objectModifiers == null || objectModifiers.Length != 10 || objectModifiers.All(x => x == 1))
                return property;

            SurfacePropertyModifier propertyModifier = property.FindFragment<SurfacePropertyModifier>() ?? new SurfacePropertyModifier();

            //ETABS order: f11, f22, f12, m11, m22, m12, v13, v23, mass, weight
            double[] modifiers = new double[]
            {
                propertyModifier.FXX * objectModifiers[0],
                propertyModifier.FYY * objectModifiers[1],
                propertyModifier.FXY * objectModifiers[2],
                propertyModifier.MXX * objectModifiers[3],
                propertyModifier.MYY * objectModifiers[4],
                propertyModifier.MXY * objectModifiers[5],
                propertyModifier.VXZ * objectModifiers[6],
                propertyModifier.VYZ * objectModifiers[7],
                propertyModifier.Mass * objectModifiers[8],
                propertyModifier.Weight * objectModifiers[9]
            };

            IEnumerable<string> roundedModifiers = modifiers
                .Select(x => Math.Round(x, 6).ToString(CultureInfo.InvariantCulture));
            string key = propertyName + "|" + string.Join("|", roundedModifiers);

            ISurfaceProperty modifiedProperty;
            if (modifiedProperties.TryGetValue(key, out modifiedProperty))
                return modifiedProperty;

            modifiedProperty = property.ApplyModifiers(fxx: modifiers[0], fyy: modifiers[1], fxy: modifiers[2],
                                                       mxx: modifiers[3], myy: modifiers[4], mxy: modifiers[5],
                                                       vxz: modifiers[6], vyz: modifiers[7],
                                                       mass: modifiers[8], weight: modifiers[9]);

            //Unique name, as the property is identified by name in ETABS and in other adapters such as Robot
            int n = 1;
            while (bhomProperties.ContainsKey($"{propertyName}_Mod{n}") || modifiedProperties.Values.Any(x => x.Name == $"{propertyName}_Mod{n}"))
                n++;

            modifiedProperty.Name = $"{propertyName}_Mod{n}";
            modifiedProperty.BHoM_Guid = Guid.NewGuid();
            modifiedProperty.Fragments.Remove(typeof(ETABSId));

            modifiedProperties[key] = modifiedProperty;

            Engine.Base.Compute.RecordNote($"Stiffness modifiers are assigned to area objects with the property {propertyName}. \n" +
                $"These panels have been given the property {modifiedProperty.Name}, a copy of {propertyName} with the property and object modifiers multiplied: \n" +
                $"f11 = {modifiers[0]}, f22 = {modifiers[1]}, f12 = {modifiers[2]}, m11 = {modifiers[3]}, m22 = {modifiers[4]}, m12 = {modifiers[5]}, " +
                $"v13 = {modifiers[6]}, v23 = {modifiers[7]}, mass = {modifiers[8]}, weight = {modifiers[9]}.");

            return modifiedProperty;
        }

        /***************************************************/

    }
}








