"""独立核对Part12配置文件身份与完整签名，只读取冻结标准声明，不导入官方实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """来源按实际字节固定，目录名称不能代替输入身份。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def verify(root):
    """逐一验证方法参数、数组秩、属性及四布局的全部标准节点身份。"""
    reference = root.parent / 'opencode/UA-.NETStandard'
    design = reference / 'tools/Opc.Ua.SourceGeneration.Core/Design'
    inputs = [design / 'StandardTypes.xml', design / 'StandardTypes.csv']
    frozen = json.loads((root / 'docs/baseline/protocol-data.json').read_text(encoding='utf-8'))
    hashes = {item['path'].replace('\\', '/'): item['sha256'] for item in frozen['inputs']}
    for path in inputs:
        if digest(path) != hashes[path.relative_to(reference).as_posix()]:
            raise ValueError('A frozen configuration file input changed: ' + str(path))
    standard = ET.parse(inputs[0]).getroot()
    namespace = {'m': 'http://opcfoundation.org/UA/ModelDesign.xsd'}
    identifiers = {row[0]: int(row[1]) for row in csv.reader(inputs[1].read_text(encoding='utf-8-sig').splitlines()) if len(row) >= 2}
    source = root / 'schema/ConfigurationFile.xml'
    local = ET.parse(source).getroot()
    checked_ids, methods, properties = [], [], []

    def identity(name, value):
        """每个数值身份必须对应准确的标准符号，不能只验证本地唯一。"""
        if identifiers[name] != int(value):
            raise ValueError('A configuration file identifier differs: ' + name)
        checked_ids.append({'name': name, 'value': int(value)})

    def definition(name):
        """从标准ObjectType的自身声明查找，不将实例编号当作类型合同。"""
        value = standard.find(f"m:ObjectType[@SymbolicName='{name}']", namespace)
        if value is None:
            raise ValueError('A standard configuration type is missing: ' + name)
        return value

    def signature(element):
        """方法类型展开后保留精确参数顺序和原始数据类型别名。"""
        target = element.get('TypeDefinition', '').split(':')[-1]
        if target:
            element = standard.find(f"m:Method[@SymbolicName='{target}']", namespace)
        if element is None:
            raise ValueError('A standard configuration method is missing.')
        result = []
        for direction in ['InputArguments', 'OutputArguments']:
            result.append(','.join(field.get('Name') + '.' + field.get('DataType').split(':')[-1] + ('[]' if field.get('ValueRank') == 'Array' else '')
                                   for field in element.findall(f'm:{direction}/m:Argument', namespace)))
        return result

    # 标准文件父类的六个方法与配置类型的两个方法共同构成实例合同。
    file_type = definition('FileType')
    configuration_type = definition('ConfigurationFileType')
    application_type = definition('ApplicationConfigurationFileType')
    standard_methods = {item.get('SymbolicName'): item for value in [file_type, configuration_type] for item in value.findall('m:Children/m:Method', namespace)}
    for method in local.findall('Method'):
        name = method.get('Name')
        if signature(standard_methods[name]) != [method.get('Inputs'), method.get('Outputs')]:
            raise ValueError('A configuration method signature differs: ' + name)
        methods.append(dict(method.attrib))
    if {item['Name'] for item in methods} != set(standard_methods):
        raise ValueError('The configuration method set is incomplete.')
    standard_properties = {item.get('SymbolicName'): item for value in [file_type, configuration_type, application_type] for item in value.findall('m:Children/m:Property', namespace)}
    names = {'Type': 'ConfigurationFileType', 'ApplicationType': 'ApplicationConfigurationFileType',
             'Declaration': 'ServerConfigurationType_ConfigurationFile', 'Instance': 'ServerConfiguration_ConfigurationFile'}
    for layout in local.findall('Layout'):
        name, prefix = layout.get('Name'), names[layout.get('Name')]
        identity(prefix, layout.get('Id'))
        fields = layout.get('Properties').split(',')
        expected_properties = {item.get('SymbolicName') for item in (configuration_type if name == 'Type' else application_type).findall('m:Children/m:Property', namespace)} if name in ['Type', 'ApplicationType'] else set(standard_properties)
        if {item.split(':')[0] for item in fields} != expected_properties:
            raise ValueError('A configuration property set is incomplete: ' + name)
        for field in fields:
            key, number, kind = field.split(':')
            official = standard_properties[key]
            expected_kind = official.get('DataType').split(':')[-1] + ('[]' if official.get('ValueRank') == 'Array' else '')
            if kind != expected_kind:
                raise ValueError('A configuration property type differs: ' + name + '.' + key)
            identity(prefix + '_' + key, number)
            properties.append({'layout': name, 'name': key, 'type': kind})
        for method in filter(None, layout.get('Methods').split(',')):
            key, number, input_id, output_id = method.split(':')
            identity(prefix + '_' + key, number)
            identity(prefix + '_' + key + '_InputArguments', input_id)
            if int(output_id):
                identity(prefix + '_' + key + '_OutputArguments', output_id)
    for method in local.find('MethodTypes').get('Identities').split(','):
        name, number, input_id, output_id = method.split(':')
        prefix = 'ConfigurationFile' + name + 'MethodType'
        identity(prefix, number)
        identity(prefix + '_InputArguments', input_id)
        if int(output_id):
            identity(prefix + '_OutputArguments', output_id)
    return {'referenceCommit': frozen['referenceCommit'], 'codeImported': False,
            'inputs': [{'path': path.relative_to(reference).as_posix(), 'sha256': digest(path)} for path in inputs],
            'declaration': {'path': source.relative_to(root).as_posix(), 'sha256': digest(source)},
            'identifiers': checked_ids, 'properties': properties, 'methods': methods}


def main():
    """只有显式更新才写正式来源清单，普通执行要求内容与已核对合同完全相同。"""
    parser = argparse.ArgumentParser(description='Verify configuration file declarations against frozen OPC UA data.')
    parser.add_argument('--update', action='store_true')
    arguments = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = verify(root)
    destination = root / 'docs/baseline/configuration-file.json'
    if arguments.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    elif json.loads(destination.read_text(encoding='utf-8')) != manifest:
        raise ValueError('The configuration file verification manifest is stale.')
    print(f"Verified {len(manifest['identifiers'])} configuration file identities, {len(manifest['properties'])} properties and {len(manifest['methods'])} method contracts; codeImported=false.")


if __name__ == '__main__':
    main()
