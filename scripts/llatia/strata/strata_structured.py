"""Strict OpenAI structured output for native runtimes without grammar decoding."""
import json


class SchemaError(ValueError):
    pass


def strict_json(text):
    def pairs(items):
        result = {}
        for key, value in items:
            if key in result:
                raise SchemaError('Duplicate JSON property: ' + key)
            result[key] = value
        return result
    def constant(_):
        raise SchemaError('Non-finite JSON value')
    return json.loads(text, object_pairs_hook=pairs, parse_constant=constant)


def prepare(payload):
    spec = payload.get('response_format')
    if not isinstance(spec, dict) or spec.get('type') != 'json_schema':
        return None
    detail = spec.get('json_schema')
    if not isinstance(detail, dict) or not isinstance(detail.get('schema'), dict):
        raise SchemaError('response_format.json_schema.schema must be an object')
    schema = detail['schema']
    def refs(value):
        if isinstance(value, dict):
            for key, node in value.items():
                if key in ('$ref', '$dynamicRef') and (not isinstance(node, str) or not node.startswith('#')):
                    raise SchemaError('Only document-local schema references are supported')
                refs(node)
        elif isinstance(value, list):
            for node in value:
                refs(node)
    refs(schema)
    try:
        from jsonschema import validators
        from referencing import Registry
        from referencing.exceptions import NoSuchResource
    except ImportError as error:
        raise RuntimeError('Strict structured output requires jsonschema>=4.23,<5') from error
    def offline(uri):
        raise NoSuchResource(ref=uri)
    validator_type = validators.validator_for(schema)
    try:
        validator_type.check_schema(schema)
    except Exception as error:
        raise SchemaError('Invalid JSON Schema') from error
    return validator_type(schema, registry=Registry(retrieve=offline))


def validate(result, validator):
    choices = result.get('choices')
    if not isinstance(choices, list) or not choices:
        raise SchemaError('Structured response has no choices')
    for choice in choices:
        message = choice.get('message', {})
        if choice.get('finish_reason') == 'tool_calls' and message.get('tool_calls'):
            continue
        if choice.get('finish_reason') != 'stop':
            raise SchemaError('Structured output was incomplete')
        content = message.get('content')
        if not isinstance(content, str):
            raise SchemaError('Structured response must contain JSON text')
        value = strict_json(content)
        try:
            error = next(validator.iter_errors(value), None)
        except Exception as error:
            raise SchemaError('Cannot resolve or validate JSON Schema') from error
        if error is not None:
            raise SchemaError('Output does not satisfy JSON Schema at /' + '/'.join(map(str, error.absolute_path)))
    return result


def generation_payload(payload, retry=False):
    request = dict(payload)
    request['stream'] = False
    request.pop('stream_options', None)
    messages = [dict(message) for message in request.get('messages', [])]
    schema = request['response_format']['json_schema']['schema']
    directive = ('Return the JSON value described by the response schema directly at the root. '
                 'Do not add a JSON, result, data, or schema-name wrapper. Do not use Markdown. '
                 'The actual schema is: ' + json.dumps(schema, ensure_ascii=False, separators=(',', ':')))
    if retry:
        directive += ' The preceding generation failed strict validation. Generate a fresh, schema-valid answer.'
    if messages and messages[0].get('role') == 'system':
        current = messages[0].get('content', '')
        messages[0]['content'] = current + '\n\n' + directive if isinstance(current, str) else [*current, {'type':'text','text':directive}]
    else:
        messages.insert(0, {'role':'system','content':directive})
    request['messages'] = messages
    return request


def stream_frames(result):
    base = {key: result[key] for key in ('id', 'created', 'model') if key in result}
    base['object'] = 'chat.completion.chunk'
    choices = []
    for index, choice in enumerate(result['choices']):
        delta = dict(choice['message'])
        if delta.get('tool_calls'):
            delta['tool_calls'] = [dict(call, index=i) for i, call in enumerate(delta['tool_calls'])]
        choices.append({'index':choice.get('index',index),'delta':delta,'finish_reason':None})
    yield dict(base, choices=choices)
    ending = [{'index':c.get('index',i),'delta':{},'finish_reason':c['finish_reason']} for i,c in enumerate(result['choices'])]
    yield dict(base, choices=ending, **({'usage':result['usage']} if 'usage' in result else {}))
